using System.Buffers;
using System.Buffers.Text;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using dotnetApp.Application.Trading.Market;

namespace dotnetApp.Application.Trading.Engine;

public abstract record MarketEvent;
public sealed record CandleEvent(Candle Candle, string Interval) : MarketEvent;
public sealed record DepthEvent(DepthSnapshot Depth) : MarketEvent;
public sealed record TradeEvent(AggTrade Trade) : MarketEvent;
public sealed record FundingEvent(FundingRate Funding) : MarketEvent;

/// <summary>
/// Public (key-less) Binance market data for the trading engine:
///   • ONE combined WebSocket carrying every kline / depth / aggTrade stream the bots need
///   • REST klines for warm-up and gap backfill
///   • futures premiumIndex polling for funding rates
/// JSON is parsed straight from the receive buffer (no string copies; decimals parsed from UTF-8).
/// </summary>
public sealed class BinanceMarketClient
{
    private const string StreamBase = "wss://stream.binance.com:9443/stream?streams=";
    private const string RestBase = "https://api.binance.com";
    private const string KlinesUrl = RestBase + "/api/v3/klines";
    private const string PremiumIndexUrl = "https://fapi.binance.com/fapi/v1/premiumIndex";

    private readonly IHttpClientFactory _http;
    private readonly ILogger _logger;

    public BinanceMarketClient(IHttpClientFactory http, ILogger logger)
    {
        _http = http;
        _logger = logger;
    }

    // ── WebSocket ────────────────────────────────────────────────────────────

    public async Task RunStreamAsync(IReadOnlyCollection<string> streams, ChannelWriter<MarketEvent> writer, CancellationToken ct)
    {
        if (streams.Count == 0) return;

        var url = new Uri(StreamBase + string.Join('/', streams));
        var backoff = TimeSpan.FromSeconds(2);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                try
                {
                    await ws.ConnectAsync(url, ct);
                    _logger.LogInformation("Trading engine stream connected ({Count} streams).", streams.Count);
                    backoff = TimeSpan.FromSeconds(2);

                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        var length = 0;
                        ValueWebSocketReceiveResult result;
                        do
                        {
                            if (length == buffer.Length)
                            {
                                var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                                Buffer.BlockCopy(buffer, 0, bigger, 0, length);
                                ArrayPool<byte>.Shared.Return(buffer);
                                buffer = bigger;
                            }
                            result = await ws.ReceiveAsync(buffer.AsMemory(length), ct);
                            length += result.Count;
                        } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                        if (result.MessageType == WebSocketMessageType.Close) break;

                        var ev = Parse(buffer.AsMemory(0, length));
                        if (ev is not null) writer.TryWrite(ev);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Trading engine stream error.");
                }

                _logger.LogInformation("Trading engine stream reconnecting in {Delay}s…", backoff.TotalSeconds);
                await Task.Delay(backoff, ct);
                backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private MarketEvent? Parse(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("stream", out var streamProp) || !root.TryGetProperty("data", out var data))
                return null;

            var stream = streamProp.GetString()!;
            var at = stream.IndexOf('@');
            var symbol = stream[..at].ToUpperInvariant();
            var kind = stream.AsSpan(at + 1);

            if (kind.StartsWith("kline_"))
            {
                var k = data.GetProperty("k");
                if (!k.GetProperty("x").GetBoolean()) return null; // only closed candles
                return new CandleEvent(ParseKline(symbol, k), k.GetProperty("i").GetString()!);
            }

            if (kind.StartsWith("depth"))
                return new DepthEvent(ParseDepth(symbol, data));

            if (kind.SequenceEqual("aggTrade"))
            {
                return new TradeEvent(new AggTrade(
                    symbol,
                    Dec(data.GetProperty("p")),
                    Dec(data.GetProperty("q")),
                    IsTakerBuy: !data.GetProperty("m").GetBoolean(), // m = buyer is maker → taker sold
                    FromMs(data.GetProperty("T").GetInt64())));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to parse market message.");
        }
        return null;
    }

    private static Candle ParseKline(string symbol, JsonElement k) => new()
    {
        Symbol = symbol,
        OpenTime = FromMs(k.GetProperty("t").GetInt64()),
        CloseTime = FromMs(k.GetProperty("T").GetInt64()),
        Open = Dec(k.GetProperty("o")),
        High = Dec(k.GetProperty("h")),
        Low = Dec(k.GetProperty("l")),
        Close = Dec(k.GetProperty("c")),
        Volume = Dec(k.GetProperty("v")),
        QuoteVolume = Dec(k.GetProperty("q")),
    };

    private static DepthSnapshot ParseDepth(string symbol, JsonElement data)
    {
        decimal bidQty = 0, askQty = 0, bestBid = 0, bestAsk = 0;
        var first = true;
        foreach (var level in data.GetProperty("bids").EnumerateArray())
        {
            if (first) { bestBid = Dec(level[0]); first = false; }
            bidQty += Dec(level[1]);
        }
        first = true;
        foreach (var level in data.GetProperty("asks").EnumerateArray())
        {
            if (first) { bestAsk = Dec(level[0]); first = false; }
            askQty += Dec(level[1]);
        }
        return new DepthSnapshot(symbol, bidQty, askQty, bestBid, bestAsk, DateTime.UtcNow);
    }

    // ── REST ─────────────────────────────────────────────────────────────────

    /// <summary>Closed klines only (the still-forming last candle is dropped).</summary>
    public async Task<List<Candle>> GetClosedCandlesAsync(CandleFeed feed, int limit, DateTime? startTime,
        DateTime? endTime, CancellationToken ct)
    {
        var url = $"{KlinesUrl}?symbol={feed.Symbol}&interval={feed.Interval}&limit={Math.Clamp(limit, 1, 1000)}";
        if (startTime is { } s) url += $"&startTime={ToMs(s)}";
        if (endTime is { } e) url += $"&endTime={ToMs(e)}";

        var client = _http.CreateClient("binance");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);

        var now = DateTime.UtcNow;
        var candles = new List<Candle>(doc.RootElement.GetArrayLength());
        foreach (var k in doc.RootElement.EnumerateArray())
        {
            var closeTime = FromMs(k[6].GetInt64());
            if (closeTime > now) continue; // still forming
            candles.Add(new Candle
            {
                Symbol = feed.Symbol,
                OpenTime = FromMs(k[0].GetInt64()),
                CloseTime = closeTime,
                Open = Dec(k[1]),
                High = Dec(k[2]),
                Low = Dec(k[3]),
                Close = Dec(k[4]),
                Volume = Dec(k[5]),
                QuoteVolume = Dec(k[7]),
            });
        }
        return candles;
    }

    /// <summary>
    /// The top <paramref name="count"/> trading spot pairs quoted in <paramref name="quote"/> by 24h quote volume.
    /// Excluded: the given bases (stablecoins, wrapped / gold tokens), leveraged tokens, and bases that trade
    /// <i>only</i> against <paramref name="quote"/> — on Binance those are tokenized equities and pegged tokens,
    /// while real coins also have USDC / FDUSD / BTC / TRY … markets.
    /// </summary>
    public async Task<List<string>> GetTopSymbolsAsync(string quote, int count, IReadOnlyCollection<string> excludeBases,
        CancellationToken ct)
    {
        var client = _http.CreateClient("binance");
        var quotesByBase = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tradable = new Dictionary<string, string>(StringComparer.Ordinal); // symbol → base

        using (var info = await JsonDocument.ParseAsync(
                   await client.GetStreamAsync(RestBase + "/api/v3/exchangeInfo?permissions=SPOT", ct), cancellationToken: ct))
        {
            foreach (var s in info.RootElement.GetProperty("symbols").EnumerateArray())
            {
                if (s.GetProperty("status").GetString() != "TRADING") continue;
                var b = s.GetProperty("baseAsset").GetString()!;
                var q = s.GetProperty("quoteAsset").GetString()!;
                if (!quotesByBase.TryGetValue(b, out var set)) quotesByBase[b] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(q);
                if (q == quote && (!s.TryGetProperty("isSpotTradingAllowed", out var spot) || spot.GetBoolean()))
                    tradable[s.GetProperty("symbol").GetString()!] = b;
            }
        }

        using var tickers = await JsonDocument.ParseAsync(
            await client.GetStreamAsync(RestBase + "/api/v3/ticker/24hr?type=MINI", ct), cancellationToken: ct);
        var ranked = new List<(string Symbol, decimal QuoteVolume)>();
        foreach (var t in tickers.RootElement.EnumerateArray())
        {
            var sym = t.GetProperty("symbol").GetString()!;
            if (!tradable.TryGetValue(sym, out var b)) continue;
            if (excludeBases.Contains(b, StringComparer.OrdinalIgnoreCase)) continue;
            if (b.EndsWith("UP") || b.EndsWith("DOWN") || b.EndsWith("BULL") || b.EndsWith("BEAR")) continue;
            if (!quotesByBase.TryGetValue(b, out var qs) || qs.Count < 2) continue; // quote-only: equities / pegged
            ranked.Add((sym, Dec(t.GetProperty("quoteVolume"))));
        }
        return ranked.OrderByDescending(r => r.QuoteVolume).Take(count).Select(r => r.Symbol).ToList();
    }

    /// <summary>One spot pair for crypto recommendations: its coin, price step and 24h traded value.</summary>
    public sealed record SpotPair(string Symbol, string BaseAsset, decimal TickSize, decimal QuoteVolume24h);

    /// <summary>
    /// Every trading spot pair quoted in <paramref name="quote"/>, busiest first, with its price step (tick
    /// size). Left out like <see cref="GetTopSymbolsAsync"/>: the given bases, leveraged tokens, and bases that
    /// trade only against <paramref name="quote"/> (tokenized equities, pegged tokens).
    /// </summary>
    public async Task<List<SpotPair>> GetSpotUniverseAsync(string quote, IReadOnlyCollection<string> excludeBases, CancellationToken ct)
    {
        var client = _http.CreateClient("binance");
        var quotesByBase = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tradable = new Dictionary<string, (string Base, decimal Tick)>(StringComparer.Ordinal);

        using (var info = await JsonDocument.ParseAsync(
                   await client.GetStreamAsync(RestBase + "/api/v3/exchangeInfo?permissions=SPOT", ct), cancellationToken: ct))
        {
            foreach (var s in info.RootElement.GetProperty("symbols").EnumerateArray())
            {
                if (s.GetProperty("status").GetString() != "TRADING") continue;
                var b = s.GetProperty("baseAsset").GetString()!;
                var q = s.GetProperty("quoteAsset").GetString()!;
                if (!quotesByBase.TryGetValue(b, out var set)) quotesByBase[b] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(q);
                if (q != quote || (s.TryGetProperty("isSpotTradingAllowed", out var spot) && !spot.GetBoolean())) continue;

                var tick = 0m;
                if (s.TryGetProperty("filters", out var filters))
                {
                    foreach (var f in filters.EnumerateArray())
                    {
                        if (f.GetProperty("filterType").GetString() != "PRICE_FILTER") continue;
                        tick = Dec(f.GetProperty("tickSize"));
                        break;
                    }
                }
                tradable[s.GetProperty("symbol").GetString()!] = (b, tick);
            }
        }

        using var tickers = await JsonDocument.ParseAsync(
            await client.GetStreamAsync(RestBase + "/api/v3/ticker/24hr?type=MINI", ct), cancellationToken: ct);
        var pairs = new List<SpotPair>();
        foreach (var t in tickers.RootElement.EnumerateArray())
        {
            var sym = t.GetProperty("symbol").GetString()!;
            if (!tradable.TryGetValue(sym, out var p)) continue;
            if (excludeBases.Contains(p.Base, StringComparer.OrdinalIgnoreCase)) continue;
            if (p.Base.EndsWith("UP") || p.Base.EndsWith("DOWN") || p.Base.EndsWith("BULL") || p.Base.EndsWith("BEAR")) continue;
            if (!quotesByBase.TryGetValue(p.Base, out var qs) || qs.Count < 2) continue;
            pairs.Add(new SpotPair(sym, p.Base, p.Tick, Dec(t.GetProperty("quoteVolume"))));
        }
        return pairs.OrderByDescending(p => p.QuoteVolume24h).ToList();
    }

    /// <summary>Latest trade price of every spot pair (one request), by symbol.</summary>
    public async Task<Dictionary<string, decimal>> GetLastPricesAsync(CancellationToken ct)
    {
        var client = _http.CreateClient("binance");
        using var doc = await JsonDocument.ParseAsync(
            await client.GetStreamAsync(RestBase + "/api/v3/ticker/price", ct), cancellationToken: ct);
        var prices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in doc.RootElement.EnumerateArray())
        {
            var price = Dec(t.GetProperty("price"));
            if (price > 0) prices[t.GetProperty("symbol").GetString()!] = price;
        }
        return prices;
    }

    /// <summary>When the pair started trading: the open time of its first daily kline.</summary>
    public async Task<DateTime?> GetListingDateAsync(string symbol, CancellationToken ct)
    {
        var first = await GetClosedCandlesAsync(new CandleFeed(symbol, "1d"), 1, new DateTime(2017, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, ct);
        return first.Count > 0 ? first[0].OpenTime : null;
    }

    public async Task<FundingRate?> GetFundingRateAsync(string symbol, CancellationToken ct)
    {
        var client = _http.CreateClient("binance");
        using var response = await client.GetAsync($"{PremiumIndexUrl}?symbol={symbol}", ct);
        if (!response.IsSuccessStatusCode) return null;
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        var r = doc.RootElement;
        return new FundingRate(
            symbol,
            Dec(r.GetProperty("lastFundingRate")),
            Dec(r.GetProperty("markPrice")),
            FromMs(r.GetProperty("nextFundingTime").GetInt64()),
            FromMs(r.GetProperty("time").GetInt64()));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Parses a Binance numeric (usually a quoted string) without allocating.</summary>
    private static decimal Dec(JsonElement e)
    {
        var raw = JsonMarshal.GetRawUtf8Value(e);
        if (raw.Length >= 2 && raw[0] == (byte)'"') raw = raw[1..^1];
        return Utf8Parser.TryParse(raw, out decimal value, out _) ? value : 0m;
    }

    private static DateTime FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
    private static long ToMs(DateTime t) => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
