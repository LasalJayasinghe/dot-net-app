namespace dotnetApp.Application.Services.Assets;

/// <summary>An instrument a portfolio of a fixed-list asset class may hold (gold, silver, a currency).</summary>
/// <param name="Symbol">What is stored on the holding, e.g. "XAU" or "EUR".</param>
/// <param name="QuoteSymbol">Feed symbol the price comes from, e.g. "GC=F" (Yahoo, via the global markets job).</param>
/// <param name="QuoteCurrency">Currency the feed quotes the instrument in ("USD" for metals).</param>
public sealed record AssetInstrument(string Symbol, string Name, string Unit, string? QuoteSymbol, string QuoteCurrency);

/// <summary>
/// Everything the app needs to know about one asset class: how holdings are priced, which base
/// currencies a portfolio may use, the default fee, and (for metals / forex) the instruments allowed.
/// Adding a class = add a <see cref="PortfolioType"/> value + an entry here + a price source in PortfolioService.
/// </summary>
public sealed record AssetClassInfo(
    PortfolioType Type,
    string Key,
    string Label,
    AssetType HoldingAssetType,
    string DefaultBaseCurrency,
    IReadOnlyList<string> BaseCurrencies,
    string QuantityUnit,
    // Fee rate used when a trade doesn't state its own (CSE uses its fixed 1.12% schedule instead).
    decimal DefaultFeeRate,
    string PriceSource,
    // Empty = any symbol from the class's market (CSE codes, Binance pairs).
    IReadOnlyList<AssetInstrument> Instruments,
    // The market shown in the dashboard's "market pulse" when the user holds this class.
    string PulseSymbol,
    string PulseLabel);

public static class AssetClassRegistry
{
    // Grams in one troy ounce: metals are held in troy oz; the UI converts from grams.
    public const decimal GramsPerTroyOunce = 31.1034768m;

    public const string GoldFeed = "GC=F";
    public const string SilverFeed = "SI=F";

    /// <summary>
    /// Currencies a Forex portfolio can hold (and that the FX service keeps rates for). The Gulf currencies
    /// are there because remittances from the Middle East are common in Sri Lanka.
    /// </summary>
    public static readonly IReadOnlyList<(string Code, string Name)> Currencies = new[]
    {
        ("USD", "US Dollar"), ("EUR", "Euro"), ("GBP", "British Pound"), ("AUD", "Australian Dollar"),
        ("CAD", "Canadian Dollar"), ("NZD", "New Zealand Dollar"), ("JPY", "Japanese Yen"),
        ("CHF", "Swiss Franc"), ("SGD", "Singapore Dollar"), ("INR", "Indian Rupee"), ("CNY", "Chinese Yuan"),
        ("AED", "UAE Dirham"), ("SAR", "Saudi Riyal"), ("QAR", "Qatari Riyal"), ("KWD", "Kuwaiti Dinar"),
    };

    private static readonly AssetClassInfo[] All =
    {
        new(PortfolioType.Stocks, "stocks", "Stocks", AssetType.Stock,
            "LKR", new[] { "LKR" }, "shares", 0m,
            "CSE trade summary (Stocks table)", Array.Empty<AssetInstrument>(),
            "ASPI", "ASPI · Colombo Stock Exchange"),

        new(PortfolioType.Crypto, "crypto", "Crypto", AssetType.Crypto,
            "USDT", new[] { "USDT" }, "coins", PortfolioService.DefaultCryptoFeeRate,
            "Binance live tickers", Array.Empty<AssetInstrument>(),
            "BTCUSDT", "BTC / USDT · Crypto"),

        new(PortfolioType.Metals, "metals", "Gold & Silver", AssetType.Metal,
            "LKR", new[] { "LKR", "USD" }, "troy oz", 0m,
            "COMEX futures via Yahoo Finance (GC=F, SI=F)",
            new[]
            {
                new AssetInstrument("XAU", "Gold", "troy oz", GoldFeed, "USD"),
                new AssetInstrument("XAG", "Silver", "troy oz", SilverFeed, "USD"),
            },
            "XAU", "XAU / USD · Gold"),

        new(PortfolioType.Forex, "forex", "Forex", AssetType.Currency,
            "LKR", new[] { "LKR", "USD" }, "units", 0m,
            "Yahoo Finance FX rates",
            Currencies.Select(c => new AssetInstrument(c.Code, c.Name, c.Code, $"{c.Code}=X", c.Code)).ToArray(),
            "USDLKR", "USD / LKR · Forex"),
    };

    public static IReadOnlyList<AssetClassInfo> Classes => All;

    public static AssetClassInfo For(PortfolioType type) => All.First(c => c.Type == type);

    // True when holdings must come from the class's fixed instrument list.
    public static bool HasFixedInstruments(PortfolioType type) => For(type).Instruments.Count > 0;

    public static AssetInstrument? Instrument(PortfolioType type, string symbol) =>
        For(type).Instruments.FirstOrDefault(i => i.Symbol.Equals(symbol.Trim(), StringComparison.OrdinalIgnoreCase));

    // Null when the symbol is acceptable for the portfolio; otherwise the reason it isn't.
    public static string? ValidateSymbol(PortfolioType type, string baseCurrency, string symbol)
    {
        var info = For(type);
        if (info.Instruments.Count == 0) return null;
        var inst = Instrument(type, symbol);
        if (inst == null)
            return $"{info.Label} portfolios hold {string.Join(", ", info.Instruments.Select(i => i.Symbol))}.";
        if (type == PortfolioType.Forex && inst.Symbol.Equals(baseCurrency, StringComparison.OrdinalIgnoreCase))
            return $"This portfolio is valued in {baseCurrency}; record {baseCurrency} as cash instead.";
        return null;
    }
}
