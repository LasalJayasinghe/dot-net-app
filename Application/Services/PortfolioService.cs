using dotnetApp.Application.Dtos;
using dotnetApp.Domain.Common;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using dotnetApp.Controllers.Api;
using dotnetApp.Application.Services.Assets;

namespace dotnetApp.Application.Services;

/// <summary>
/// Manages user portfolios of every asset class (<see cref="AssetClassRegistry"/>) and calculates live
/// valuations and cross-currency Net Worth aggregation (<see cref="FxRates"/>).
///
/// Prices: CSE stocks come from the Stocks table (refreshed by AlertJob from CSE's tradeSummary),
/// crypto from the Binance WebSocket feed, gold / silver from COMEX futures and currencies from FX rates
/// (both via the global-markets feed). All holdings of a request are priced with ONE stocks query.
/// Stock P/L is net of CSE selling charges (<see cref="CseFees.SellRate"/>).
/// </summary>
public class PortfolioService
{
    private readonly AppDbContext  _db;
    private readonly BinanceService _binance;
    private readonly StockService _stocks;
    private readonly FxRateService _fx;
    private readonly GlobalMarketStore _globalQuotes;
    private readonly ILogger<PortfolioService> _logger;

    public PortfolioService(
        AppDbContext db, BinanceService binance, StockService stocks, FxRateService fx,
        GlobalMarketStore globalQuotes, ILogger<PortfolioService> logger)
    {
        _db      = db;
        _binance = binance;
        _stocks  = stocks;
        _fx      = fx;
        _globalQuotes = globalQuotes;
        _logger  = logger;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Portfolio CRUD
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<PortfolioDetailDto> CreatePortfolioAsync(string userId, CreatePortfolioRequest req)
    {
        var portfolio = new Portfolio
        {
            UserId       = userId,
            Name         = req.Name,
            Type         = req.Type,
            BaseCurrency = req.BaseCurrency.ToUpperInvariant(),
            Description  = req.Description
        };

        _db.Portfolios.Add(portfolio);
        await _db.SaveChangesAsync();

        return ToDetailDto(portfolio, new List<HoldingDto>(), Valuation.Empty, realizedProfitLoss: 0);
    }

    public async Task<List<PortfolioSummaryDto>> GetUserPortfoliosAsync(string userId, PortfolioType? filter = null)
    {
        var query = _db.Portfolios
            .Include(p => p.Holdings)
            .Where(p => p.UserId == userId);

        if (filter.HasValue)
            query = query.Where(p => p.Type == filter.Value);

        var portfolios = await query.OrderByDescending(p => p.CreatedAt).ToListAsync();
        var fx = await RatesForAsync(portfolios);
        var quotes = await LoadQuotesAsync(portfolios, fx);

        return portfolios.Select(p => ToSummaryDto(p, ValuePortfolio(p, quotes), fx)).ToList();
    }

    public async Task<PortfolioDetailDto?> GetPortfolioDetailAsync(string userId, int portfolioId)
    {
        var portfolio = await _db.Portfolios
            .Include(p => p.Holdings)
            .FirstOrDefaultAsync(p => p.Id == portfolioId && p.UserId == userId);

        if (portfolio == null) return null;

        var quotes = await LoadQuotesAsync(new[] { portfolio }, await RatesForAsync(new[] { portfolio }));
        var valuation = ValuePortfolio(portfolio, quotes);
        var activity = _stocks.GetCachedActivity();

        var holdingDtos = portfolio.Holdings
            .Select(h => BuildHoldingDto(h, portfolio, quotes, valuation.Value, activity))
            .ToList();

        var realized = await _db.PortfolioTransactions.AsNoTracking()
            .Where(t => t.PortfolioId == portfolioId && t.RealizedProfitLoss != null)
            .SumAsync(t => t.RealizedProfitLoss) ?? 0m;

        return ToDetailDto(portfolio, holdingDtos, valuation, realized);
    }

    /// <summary>Cheap ownership check — no pricing, no holdings load.</summary>
    public Task<bool> OwnsPortfolioAsync(string userId, int portfolioId)
        => _db.Portfolios.AsNoTracking().AnyAsync(p => p.Id == portfolioId && p.UserId == userId);

    public async Task<bool> UpdatePortfolioAsync(string userId, int portfolioId, UpdatePortfolioRequest req)
    {
        var portfolio = await _db.Portfolios.FirstOrDefaultAsync(p => p.Id == portfolioId && p.UserId == userId);
        if (portfolio == null) return false;

        if (!string.IsNullOrWhiteSpace(req.Name))        portfolio.Name        = req.Name;
        if (req.Description != null)                     portfolio.Description = req.Description;

        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> DeletePortfolioAsync(string userId, int portfolioId)
    {
        var portfolio = await _db.Portfolios.FirstOrDefaultAsync(p => p.Id == portfolioId && p.UserId == userId);
        if (portfolio == null) return false;

        _db.Portfolios.Remove(portfolio);
        await _db.SaveChangesAsync();
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Holdings CRUD
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(bool success, string message, HoldingDto? holding)> AddOrUpdateHoldingAsync(
        string userId, int portfolioId, AddHoldingRequest req)
    {
        var portfolio = await _db.Portfolios
            .Include(p => p.Holdings)
            .FirstOrDefaultAsync(p => p.Id == portfolioId && p.UserId == userId);

        if (portfolio == null) return (false, "Portfolio not found.", null);

        var symbol    = req.Symbol.Trim().ToUpperInvariant();
        if (AssetClassRegistry.ValidateSymbol(portfolio.Type, portfolio.BaseCurrency, symbol) is { } invalid)
            return (false, invalid, null);
        var assetType = AssetClassRegistry.For(portfolio.Type).HoldingAssetType;

        var existing = portfolio.Holdings.FirstOrDefault(h => h.Symbol == symbol);
        if (existing != null)
        {
            // Update via weighted average for re-buys
            decimal totalQty     = existing.Quantity + req.Quantity;
            decimal weightedAvg  = ((existing.Quantity * existing.AverageBuyPrice) + (req.Quantity * req.AverageBuyPrice)) / totalQty;
            existing.Quantity        = totalQty;
            existing.AverageBuyPrice = weightedAvg;
            existing.UpdatedAt       = DateTime.UtcNow;
            if (req.Notes != null) existing.Notes = req.Notes;
        }
        else
        {
            portfolio.Holdings.Add(new PortfolioHolding
            {
                PortfolioId      = portfolioId,
                Symbol           = symbol,
                AssetType        = assetType,
                Quantity         = req.Quantity,
                AverageBuyPrice  = req.AverageBuyPrice,
                Notes            = req.Notes
            });
        }

        // A position added without paying from cash (e.g. one you already held).
        Record(portfolio, PortfolioTransactionType.Buy, symbol, req.Quantity, req.AverageBuyPrice,
            fees: 0, cashChange: 0, notes: req.Notes ?? "Added without using cash");

        await _db.SaveChangesAsync();

        // Return the holding DTO with current price (weight relative to the updated portfolio)
        var quotes = await LoadQuotesAsync(new[] { portfolio }, await RatesForAsync(new[] { portfolio }));
        var valuation = ValuePortfolio(portfolio, quotes);
        var h = existing ?? portfolio.Holdings.Last();
        var dto = BuildHoldingDto(h, portfolio, quotes, valuation.Value, _stocks.GetCachedActivity());
        return (true, "Holding saved.", dto);
    }

    public async Task<bool> DeleteHoldingAsync(string userId, int portfolioId, int holdingId)
    {
        var holding = await _db.PortfolioHoldings
            .Include(h => h.Portfolio)
            .FirstOrDefaultAsync(h => h.Id == holdingId && h.PortfolioId == portfolioId && h.Portfolio.UserId == userId);

        if (holding == null) return false;

        Record(holding.Portfolio, PortfolioTransactionType.HoldingAdjustment, holding.Symbol, -holding.Quantity,
            holding.AverageBuyPrice, fees: 0, cashChange: 0,
            notes: $"Removed holding ({holding.Quantity:0.########} @ {holding.AverageBuyPrice:0.####})");
        _db.PortfolioHoldings.Remove(holding);
        await _db.SaveChangesAsync();
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Net Worth (cross-currency aggregation)
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<NetWorthOverviewDto> GetNetWorthAsync(string userId)
        => (await GetBookAsync(userId, includeHoldings: false)).NetWorth;

    /// <summary>A holding with the portfolio it sits in, for cross-portfolio views (dashboard movers).</summary>
    public sealed record BookHolding(PortfolioSummaryDto Portfolio, HoldingDto Holding);

    /// <summary>Net worth plus (optionally) every holding, priced once — what the dashboard needs.</summary>
    public sealed record Book(NetWorthOverviewDto NetWorth, List<BookHolding> Holdings, FxRates Rates);

    public async Task<Book> GetBookAsync(string userId, bool includeHoldings, CancellationToken ct = default)
    {
        var portfolios = await _db.Portfolios.AsNoTracking()
            .Include(p => p.Holdings)
            .Where(p => p.UserId == userId)
            .ToListAsync(ct);

        var fx = await RatesForAsync(portfolios, ct);
        var quotes = await LoadQuotesAsync(portfolios, fx);
        var activity = includeHoldings ? _stocks.GetCachedActivity() : null;

        decimal totalNetWorthLkr = 0, totalNetWorthUsdt = 0, totalPnlLkr = 0, totalPnlUsdt = 0;
        decimal totalCashLkr = 0, totalTodayLkr = 0, totalTodayUsdt = 0, totalCostLkr = 0;
        var summaries = new List<PortfolioSummaryDto>();
        var holdings = new List<BookHolding>();
        var byClass = new Dictionary<PortfolioType, AssetClassAllocationDto>();

        foreach (var p in portfolios.OrderByDescending(p => p.CreatedAt))
        {
            var v = ValuePortfolio(p, quotes);
            var rateToLkr = fx.Rate(p.BaseCurrency, "LKR");
            var rateToUsdt = fx.Rate(p.BaseCurrency, "USDT");

            totalNetWorthLkr  += v.Value * rateToLkr;
            totalNetWorthUsdt += v.Value * rateToUsdt;
            totalPnlLkr       += v.ProfitLoss * rateToLkr;
            totalPnlUsdt      += v.ProfitLoss * rateToUsdt;
            totalCashLkr      += v.Cash * rateToLkr;
            totalTodayLkr     += v.TodayProfitLoss * rateToLkr;
            totalTodayUsdt    += v.TodayProfitLoss * rateToUsdt;
            totalCostLkr      += v.Cost * rateToLkr;

            var summary = ToSummaryDto(p, v, fx);
            summaries.Add(summary);

            var info = AssetClassRegistry.For(p.Type);
            if (!byClass.TryGetValue(p.Type, out var slice))
                byClass[p.Type] = slice = new AssetClassAllocationDto { AssetClass = info.Key, Label = info.Label };
            slice.ValueLkr += v.Value * rateToLkr;
            slice.CashLkr += v.Cash * rateToLkr;
            slice.ProfitLossLkr += v.ProfitLoss * rateToLkr;
            slice.TodayProfitLossLkr += v.TodayProfitLoss * rateToLkr;
            slice.PortfolioCount++;
            slice.HoldingCount += p.Holdings.Count;

            if (includeHoldings)
                foreach (var h in p.Holdings)
                    holdings.Add(new BookHolding(summary, BuildHoldingDto(h, p, quotes, v.Value, activity)));
        }

        foreach (var slice in byClass.Values)
        {
            slice.Percent = totalNetWorthLkr > 0 ? Math.Round(slice.ValueLkr / totalNetWorthLkr * 100, 2) : 0;
            slice.ValueLkr = Math.Round(slice.ValueLkr, 2);
            slice.CashLkr = Math.Round(slice.CashLkr, 2);
            slice.ProfitLossLkr = Math.Round(slice.ProfitLossLkr, 2);
            slice.TodayProfitLossLkr = Math.Round(slice.TodayProfitLossLkr, 2);
        }

        var previousLkr = totalNetWorthLkr - totalTodayLkr;
        var netWorth = new NetWorthOverviewDto
        {
            TotalNetWorthLkr = totalNetWorthLkr,
            TotalNetWorthUsdt = totalNetWorthUsdt,
            TotalProfitLossLkr = totalPnlLkr,
            TotalProfitLossUsdt = totalPnlUsdt,
            TotalCashLkr = totalCashLkr,
            TotalCostLkr = Math.Round(totalCostLkr, 2),
            TodayProfitLossLkr = Math.Round(totalTodayLkr, 2),
            TodayProfitLossUsdt = Math.Round(totalTodayUsdt, 4),
            TodayProfitLossPercent = previousLkr > 0 ? Math.Round(totalTodayLkr / previousLkr * 100, 2) : 0,
            UsdtToLkrRate = fx.UsdtToLkr,
            LkrToUsdtRate = fx.LkrToUsdt,
            UsdToLkrRate = Math.Round(fx.UsdToLkr, 4),
            Allocation = byClass.Values.OrderByDescending(a => a.ValueLkr).ToList(),
            Portfolios = summaries
        };
        return new Book(netWorth, holdings, fx);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Trades, cash and the ledger
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Binance spot fee used when a crypto trade doesn't state its own.</summary>
    public const decimal DefaultCryptoFeeRate = 0.001m;

    /// <summary>
    /// Buy or sell. CSE trades use the standard 1.12% charges (the same ones the P/L uses); crypto uses
    /// the given fee or 0.1%. Buys raise the holding at a weighted average and (by default) take the cost
    /// from cash; sells reduce it, add the net proceeds to cash and record realised P/L.
    /// </summary>
    public async Task<(bool Success, string Message, PortfolioDetailDto? Detail)> TradeAsync(
        string userId, int portfolioId, TradeRequest req)
    {
        var portfolio = await _db.Portfolios
            .Include(p => p.Holdings)
            .FirstOrDefaultAsync(p => p.Id == portfolioId && p.UserId == userId);
        if (portfolio == null) return (false, "Portfolio not found.", null);

        var isStock = portfolio.Type == PortfolioType.Stocks;
        var assetClass = AssetClassRegistry.For(portfolio.Type);
        var symbol = req.Symbol.Trim().ToUpperInvariant();
        if (AssetClassRegistry.ValidateSymbol(portfolio.Type, portfolio.BaseCurrency, symbol) is { } invalid)
            return (false, invalid, null);
        var gross = req.Quantity * req.Price;
        var holding = portfolio.Holdings.FirstOrDefault(h => h.Symbol == symbol);
        var ccy = portfolio.BaseCurrency;

        if (string.Equals(req.Side, "Buy", StringComparison.OrdinalIgnoreCase))
        {
            // Stocks keep the raw trade price as the average (fees are added in the valuation, as in
            // ATrad); crypto folds the fee into the average so its P/L is after fees too.
            decimal fees, cashCost, costAdded;
            if (isStock)
            {
                cashCost = CseFees.CostWithBuyFees(gross);
                fees = cashCost - gross;
                costAdded = gross;
            }
            else
            {
                fees = req.Fees ?? Math.Round(gross * assetClass.DefaultFeeRate, 8);
                cashCost = gross + fees;
                costAdded = cashCost;
            }

            if (req.UseCash && portfolio.CashBalance < cashCost)
                return (false,
                    $"Not enough cash: {ccy} {portfolio.CashBalance:#,0.##} available, this buy needs {ccy} {cashCost:#,0.##}. " +
                    "Deposit first, or untick \"Pay from cash\" to record a position you already had.", null);

            if (holding == null)
            {
                holding = new PortfolioHolding
                {
                    PortfolioId = portfolioId,
                    Symbol = symbol,
                    AssetType = assetClass.HoldingAssetType,
                    Quantity = req.Quantity,
                    AverageBuyPrice = costAdded / req.Quantity,
                    Notes = req.Notes,
                };
                portfolio.Holdings.Add(holding);
            }
            else
            {
                var qty = holding.Quantity + req.Quantity;
                holding.AverageBuyPrice = (holding.Quantity * holding.AverageBuyPrice + costAdded) / qty;
                holding.Quantity = qty;
                holding.UpdatedAt = DateTime.UtcNow;
            }

            var cashChange = req.UseCash ? -cashCost : 0;
            portfolio.CashBalance += cashChange;
            Record(portfolio, PortfolioTransactionType.Buy, symbol, req.Quantity, req.Price, fees, cashChange,
                req.Notes ?? (req.UseCash ? null : "Added without using cash"));
        }
        else if (string.Equals(req.Side, "Sell", StringComparison.OrdinalIgnoreCase))
        {
            if (holding == null) return (false, $"You don't hold {symbol} in this portfolio.", null);
            if (req.Quantity > holding.Quantity)
                return (false, $"You hold {holding.Quantity:0.########} {symbol}; you can't sell {req.Quantity:0.########}.", null);

            decimal fees, proceeds, costBasis;
            if (isStock)
            {
                proceeds = CseFees.NetOfSale(gross);
                fees = gross - proceeds;
                costBasis = CseFees.CostWithBuyFees(req.Quantity * holding.AverageBuyPrice);
            }
            else
            {
                fees = req.Fees ?? Math.Round(gross * assetClass.DefaultFeeRate, 8);
                proceeds = gross - fees;
                costBasis = req.Quantity * holding.AverageBuyPrice;
            }

            holding.Quantity -= req.Quantity;
            holding.UpdatedAt = DateTime.UtcNow;
            // Sold out (allowing for dust from fractional crypto amounts): drop the holding.
            if (holding.Quantity <= 0.00000001m) _db.PortfolioHoldings.Remove(holding);

            var cashChange = req.UseCash ? proceeds : 0;
            portfolio.CashBalance += cashChange;
            Record(portfolio, PortfolioTransactionType.Sell, symbol, req.Quantity, req.Price, fees, cashChange,
                req.Notes, realized: proceeds - costBasis);
        }
        else
        {
            return (false, "Side must be Buy or Sell.", null);
        }

        await _db.SaveChangesAsync();
        return (true, "Trade recorded.", await GetPortfolioDetailAsync(userId, portfolioId));
    }

    /// <summary>Deposit, withdraw, or set the cash balance to match the broker / exchange.</summary>
    public async Task<(bool Success, string Message, PortfolioDetailDto? Detail)> ChangeCashAsync(
        string userId, int portfolioId, CashRequest req)
    {
        var portfolio = await _db.Portfolios.FirstOrDefaultAsync(p => p.Id == portfolioId && p.UserId == userId);
        if (portfolio == null) return (false, "Portfolio not found.", null);

        var ccy = portfolio.BaseCurrency;
        PortfolioTransactionType type;
        decimal change;
        switch (req.Action.Trim().ToLowerInvariant())
        {
            case "deposit":
                if (req.Amount <= 0) return (false, "Deposit amount must be greater than zero.", null);
                type = PortfolioTransactionType.Deposit;
                change = req.Amount;
                break;
            case "withdraw":
                if (req.Amount <= 0) return (false, "Withdrawal amount must be greater than zero.", null);
                if (req.Amount > portfolio.CashBalance)
                    return (false, $"Only {ccy} {portfolio.CashBalance:#,0.##} is available to withdraw.", null);
                type = PortfolioTransactionType.Withdrawal;
                change = -req.Amount;
                break;
            case "set":
                if (req.Amount < 0) return (false, "Cash balance can't be negative.", null);
                type = PortfolioTransactionType.CashAdjustment;
                change = req.Amount - portfolio.CashBalance;
                if (change == 0) return (true, "Cash balance unchanged.", await GetPortfolioDetailAsync(userId, portfolioId));
                break;
            default:
                return (false, "Action must be Deposit, Withdraw or Set.", null);
        }

        portfolio.CashBalance += change;
        Record(portfolio, type, null, null, null, fees: 0, cashChange: change, req.Notes);
        await _db.SaveChangesAsync();
        return (true, "Cash updated.", await GetPortfolioDetailAsync(userId, portfolioId));
    }

    /// <summary>Corrects a holding's quantity / average price (no cash moves); the old values are kept in the ledger.</summary>
    public async Task<(bool Success, string Message, PortfolioDetailDto? Detail)> UpdateHoldingAsync(
        string userId, int portfolioId, int holdingId, UpdateHoldingRequest req)
    {
        var holding = await _db.PortfolioHoldings
            .Include(h => h.Portfolio)
            .FirstOrDefaultAsync(h => h.Id == holdingId && h.PortfolioId == portfolioId && h.Portfolio.UserId == userId);
        if (holding == null) return (false, "Holding not found.", null);

        var was = $"{holding.Quantity:0.########} @ {holding.AverageBuyPrice:0.####}";
        Record(holding.Portfolio, PortfolioTransactionType.HoldingAdjustment, holding.Symbol,
            req.Quantity - holding.Quantity, req.AverageBuyPrice, fees: 0, cashChange: 0,
            req.Notes ?? $"Corrected from {was}");

        holding.Quantity = req.Quantity;
        holding.AverageBuyPrice = req.AverageBuyPrice;
        holding.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return (true, "Holding updated.", await GetPortfolioDetailAsync(userId, portfolioId));
    }

    /// <summary>Newest first; null when the portfolio isn't the user's.</summary>
    public async Task<List<PortfolioTransactionDto>?> GetTransactionsAsync(string userId, int portfolioId, int limit)
    {
        if (!await OwnsPortfolioAsync(userId, portfolioId)) return null;
        return await _db.PortfolioTransactions.AsNoTracking()
            .Where(t => t.PortfolioId == portfolioId)
            .OrderByDescending(t => t.ExecutedAt).ThenByDescending(t => t.Id)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(t => new PortfolioTransactionDto
            {
                Id = t.Id,
                Type = t.Type.ToString(),
                Symbol = t.Symbol,
                Quantity = t.Quantity,
                Price = t.Price,
                Fees = t.Fees,
                CashChange = t.CashChange,
                CashBalanceAfter = t.CashBalanceAfter,
                RealizedProfitLoss = t.RealizedProfitLoss,
                Notes = t.Notes,
                ExecutedAt = t.ExecutedAt,
            })
            .ToListAsync();
    }

    /// <summary>Adds a ledger entry. Call after changing CashBalance so CashBalanceAfter is right.</summary>
    private void Record(
        Portfolio portfolio, PortfolioTransactionType type, string? symbol, decimal? quantity, decimal? price,
        decimal fees, decimal cashChange, string? notes, decimal? realized = null)
    {
        _db.PortfolioTransactions.Add(new PortfolioTransaction
        {
            PortfolioId = portfolio.Id,
            Type = type,
            Symbol = symbol,
            Quantity = quantity,
            Price = price,
            Fees = Math.Round(fees, 8),
            CashChange = Math.Round(cashChange, 8),
            CashBalanceAfter = Math.Round(portfolio.CashBalance, 8),
            RealizedProfitLoss = realized is { } r ? Math.Round(r, 8) : null,
            Notes = notes is { Length: > 255 } ? notes[..255] : notes,
        });
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Private helpers
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Brings a stocks portfolio in line with a broker (ATrad) holdings report <b>through the ledger</b>
    /// instead of wiping it: holdings are matched by CSE code and only the differences are applied.
    ///   new position      → Buy at the report's average price
    ///   more shares       → Buy of the extra shares at the implied price
    ///                        ((new qty × new avg − old qty × old avg) ÷ extra shares)
    ///   fewer shares      → HoldingAdjustment (the report has no sale price, so no realised P/L)
    ///   average corrected → HoldingAdjustment
    ///   not in the report → holding removed + HoldingAdjustment
    /// Cash is never moved (the report doesn't show how positions were paid for); unchanged holdings keep
    /// their id, notes and history. Null when the portfolio isn't the user's.
    /// </summary>
    public async Task<(bool Success, string Message, PortfolioSyncResultDto? Result)> SyncHoldingsAsync(
        int portfolioId, string userId, List<ParsedHoldingDto> parsedHoldings)
    {
        var portfolio = await _db.Portfolios
            .Include(p => p.Holdings)
            .FirstOrDefaultAsync(p => p.Id == portfolioId && p.UserId == userId);
        if (portfolio == null) return (false, "Portfolio not found.", null);
        if (portfolio.Type != PortfolioType.Stocks)
            return (false, "Broker reports can only be synced into a stocks portfolio.", null);

        // The report may list a code twice (e.g. separate CDS accounts): combine at a weighted average.
        var target = parsedHoldings
            .Where(h => !string.IsNullOrWhiteSpace(h.Symbol) && h.Quantity > 0)
            .GroupBy(h => CseSymbols.ToLookup(h.Symbol.Trim().ToUpperInvariant()))
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var qty = g.Sum(h => h.Quantity);
                    return (Quantity: qty, Average: g.Sum(h => h.Quantity * h.AverageBuyPrice) / qty);
                });

        var result = new PortfolioSyncResultDto();
        const string source = "ATrad sync";
        static string Q(decimal q) => q.ToString("#,0.####");
        static string P(decimal p) => p.ToString("#,0.00##");

        // Existing holdings, matched by normalised code ("COMB" and "COMB.N0000" are the same stock).
        foreach (var holding in portfolio.Holdings.ToList())
        {
            var key = CseSymbols.ToLookup(holding.Symbol);
            if (!target.Remove(key, out var t))
            {
                Record(portfolio, PortfolioTransactionType.HoldingAdjustment, holding.Symbol, -holding.Quantity,
                    holding.AverageBuyPrice, fees: 0, cashChange: 0,
                    $"{source}: no longer in the report (was {Q(holding.Quantity)} @ {P(holding.AverageBuyPrice)})");
                _db.PortfolioHoldings.Remove(holding);
                result.Changes.Add(new PortfolioSyncChangeDto { Symbol = holding.Symbol, Action = "Removed", OldQuantity = holding.Quantity, OldAverage = holding.AverageBuyPrice });
                result.Removed++;
                continue;
            }

            var (newQty, newAvg) = (t.Quantity, Math.Round(t.Average, 8));
            var (oldQty, oldAvg) = (holding.Quantity, holding.AverageBuyPrice);
            if (newQty == oldQty && Math.Abs(newAvg - oldAvg) < 0.0001m)
            {
                result.Unchanged++;
                continue;
            }

            var change = new PortfolioSyncChangeDto
            {
                Symbol = holding.Symbol, OldQuantity = oldQty, OldAverage = oldAvg, NewQuantity = newQty, NewAverage = newAvg,
            };
            if (newQty > oldQty)
            {
                var added = newQty - oldQty;
                var implied = (newQty * newAvg - oldQty * oldAvg) / added;
                var price = implied > 0 ? Math.Round(implied, 4) : newAvg;
                Record(portfolio, PortfolioTransactionType.Buy, holding.Symbol, added, price, fees: 0, cashChange: 0,
                    $"{source}: {Q(oldQty)} → {Q(newQty)} shares, avg {P(oldAvg)} → {P(newAvg)}" +
                    (implied > 0 ? " (price implied by the new average)" : ""));
                change.Action = "Bought";
            }
            else
            {
                Record(portfolio, PortfolioTransactionType.HoldingAdjustment, holding.Symbol, newQty - oldQty, newAvg,
                    fees: 0, cashChange: 0,
                    newQty < oldQty
                        ? $"{source}: {Q(oldQty)} → {Q(newQty)} shares (sold or transferred; the report has no sale price)"
                        : $"{source}: average {P(oldAvg)} → {P(newAvg)}");
                change.Action = newQty < oldQty ? "Reduced" : "AverageCorrected";
            }

            holding.Quantity = newQty;
            holding.AverageBuyPrice = newAvg;
            holding.UpdatedAt = DateTime.UtcNow;
            result.Changes.Add(change);
            result.Updated++;
        }

        // Codes only in the report: new positions.
        foreach (var (symbol, t) in target)
        {
            var avg = Math.Round(t.Average, 8);
            portfolio.Holdings.Add(new PortfolioHolding
            {
                PortfolioId = portfolioId,
                Symbol = symbol,
                AssetType = AssetType.Stock,
                Quantity = t.Quantity,
                AverageBuyPrice = avg,
            });
            Record(portfolio, PortfolioTransactionType.Buy, symbol, t.Quantity, avg, fees: 0, cashChange: 0,
                $"{source}: new position");
            result.Changes.Add(new PortfolioSyncChangeDto { Symbol = symbol, Action = "Added", NewQuantity = t.Quantity, NewAverage = avg });
            result.Added++;
        }

        await _db.SaveChangesAsync();
        result.Count = parsedHoldings.Count;
        return (true, "Synced.", result);
    }

    /// <summary>Current and previous-session price for one holding.</summary>
    private sealed record Quote(decimal Price, decimal PreviousClose, string? Name);

    /// <summary>
    /// Portfolio totals. Value = holdings + uninvested cash; Cost and ProfitLoss are about the holdings
    /// (cash has no P/L). ProfitLoss is net of CSE selling charges for stock portfolios.
    /// </summary>
    private sealed record Valuation(
        decimal Value, decimal HoldingsValue, decimal Cash, decimal Cost, decimal ProfitLoss, decimal ProfitLossPercent,
        decimal TodayProfitLoss, decimal TodayProfitLossPercent)
    {
        public static readonly Valuation Empty = new(0, 0, 0, 0, 0, 0, 0, 0);
    }

    /// <summary>
    /// Key into the quote map: CSE symbols are normalised ("COMB" → "COMB.N0000"); metals and currencies
    /// are priced in the portfolio's base currency, so it is part of their key.
    /// </summary>
    private static string QuoteKey(Portfolio p, string symbol) => p.Type switch
    {
        PortfolioType.Stocks => "S:" + CseSymbols.ToLookup(symbol),
        PortfolioType.Crypto => "C:" + symbol.ToUpperInvariant(),
        _ => $"{p.Type}:{p.BaseCurrency}:{symbol.ToUpperInvariant()}",
    };

    /// <summary>FX for a set of portfolios; makes sure the feed is loaded when metals / forex need it.</summary>
    private Task<FxRates> RatesForAsync(IEnumerable<Portfolio> portfolios, CancellationToken ct = default)
        => _fx.GetRatesAsync(
            needFeed: portfolios.Any(p => p.Type is PortfolioType.Metals or PortfolioType.Forex && p.Holdings.Count > 0), ct);

    /// <summary>
    /// Prices every holding of the given portfolios: one Stocks query for all CSE symbols,
    /// Binance's in-memory 24h tickers for crypto (previous close = 24h open), COMEX futures × FX for
    /// metals and FX rates for currencies (previous close = the feed's previous close).
    /// </summary>
    private async Task<Dictionary<string, Quote>> LoadQuotesAsync(IEnumerable<Portfolio> portfolios, FxRates fx)
    {
        var quotes = new Dictionary<string, Quote>(StringComparer.OrdinalIgnoreCase);
        var cseSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in portfolios)
        {
            foreach (var h in p.Holdings)
            {
                if (p.Type == PortfolioType.Stocks)
                {
                    cseSymbols.Add(CseSymbols.ToLookup(h.Symbol));
                    continue;
                }

                var key = QuoteKey(p, h.Symbol);
                if (quotes.ContainsKey(key)) continue;

                switch (p.Type)
                {
                    case PortfolioType.Crypto:
                    {
                        var ticker = _binance.GetTicker(h.Symbol);
                        var price = ticker?.LastPrice ?? _binance.Prices.GetValueOrDefault(h.Symbol.ToUpperInvariant(), 0);
                        quotes[key] = new Quote(price, ticker?.OpenPrice ?? 0, null);
                        break;
                    }
                    case PortfolioType.Metals:
                    {
                        var inst = AssetClassRegistry.Instrument(p.Type, h.Symbol);
                        var feed = inst?.QuoteSymbol is { } qs ? _globalQuotes.Quote(qs) : null;
                        if (inst == null || feed is not { Price: > 0 }) { quotes[key] = new Quote(0, 0, inst?.Name); break; }
                        var rate = fx.Rate(inst.QuoteCurrency, p.BaseCurrency);
                        var prevRate = fx.PreviousRate(inst.QuoteCurrency, p.BaseCurrency);
                        quotes[key] = new Quote(feed.Price * rate, feed.PreviousClose * prevRate, inst.Name);
                        break;
                    }
                    case PortfolioType.Forex:
                    {
                        var inst = AssetClassRegistry.Instrument(p.Type, h.Symbol);
                        quotes[key] = new Quote(
                            fx.Rate(h.Symbol, p.BaseCurrency), fx.PreviousRate(h.Symbol, p.BaseCurrency), inst?.Name);
                        break;
                    }
                }
            }
        }

        if (cseSymbols.Count > 0)
        {
            var lookups = cseSymbols.ToList();
            var rows = await _db.Stocks.AsNoTracking()
                .Where(s => lookups.Contains(s.Symbol))
                .Select(s => new { s.Symbol, s.Name, s.Price, s.ClosingPrice, s.PreviousClose })
                .ToListAsync();

            foreach (var r in rows)
                quotes["S:" + r.Symbol.ToUpperInvariant()] =
                    new Quote(r.Price > 0 ? r.Price : r.ClosingPrice, r.PreviousClose, r.Name);
        }

        return quotes;
    }

    private static (decimal Price, decimal PreviousClose) PriceOf(
        PortfolioHolding h, Portfolio p, Dictionary<string, Quote> quotes)
    {
        if (!quotes.TryGetValue(QuoteKey(p, h.Symbol), out var q)) return (0, 0);
        // No previous close (e.g. first listing day): treat today's change as zero.
        return (q.Price, q.PreviousClose > 0 ? q.PreviousClose : q.Price);
    }

    /// <summary>
    /// Cost basis of a holding. CSE average buy prices are raw trade prices (as in ATrad), so the
    /// 1.12% buy charges are added; crypto uses the price as entered.
    /// </summary>
    private static decimal CostOf(PortfolioHolding h, bool isStock) =>
        isStock ? CseFees.CostWithBuyFees(h.Quantity * h.AverageBuyPrice) : h.Quantity * h.AverageBuyPrice;

    private static Valuation ValuePortfolio(Portfolio p, Dictionary<string, Quote> quotes)
    {
        var isStock = p.Type == PortfolioType.Stocks;
        decimal value = 0, cost = 0, previousValue = 0;
        foreach (var h in p.Holdings)
        {
            var (price, prevClose) = PriceOf(h, p, quotes);
            value         += h.Quantity * price;
            cost          += CostOf(h, isStock);
            previousValue += h.Quantity * prevClose;
        }

        // Stocks: P/L after both buy and sell charges, so P/L is exactly 0 at the break-even price.
        var pnl = isStock ? CseFees.NetOfSale(value) - cost : value - cost;
        var today = value - previousValue;

        // Cash doesn't move day to day, but it is part of yesterday's portfolio value too.
        var cash = p.CashBalance;
        var previousTotal = previousValue + cash;

        return new Valuation(
            value + cash, value, cash, cost, pnl,
            cost > 0 ? pnl / cost * 100 : 0,
            today,
            previousTotal > 0 ? today / previousTotal * 100 : 0);
    }

    private static HoldingDto BuildHoldingDto(
        PortfolioHolding h, Portfolio p, Dictionary<string, Quote> quotes, decimal portfolioValue,
        IReadOnlyDictionary<string, StockActivityDto>? activity)
    {
        var isStock = p.Type == PortfolioType.Stocks;
        quotes.TryGetValue(QuoteKey(p, h.Symbol), out var quote);
        var (currentPrice, prevClose) = PriceOf(h, p, quotes);

        decimal currentValue = h.Quantity * currentPrice;
        decimal cost         = CostOf(h, isStock);
        decimal pnl          = isStock ? CseFees.NetOfSale(currentValue) - cost : currentValue - cost;
        decimal pnlPct       = cost > 0 ? (pnl / cost) * 100 : 0;
        decimal dayChange    = currentPrice - prevClose;

        StockActivityDto? act = null;
        if (isStock) activity?.TryGetValue(CseSymbols.ToLookup(h.Symbol), out act);

        return new HoldingDto
        {
            Id                  = h.Id,
            Symbol              = h.Symbol,
            Name                = quote?.Name,
            AssetType           = h.AssetType.ToString(),
            Quantity            = h.Quantity,
            AverageBuyPrice     = h.AverageBuyPrice,
            CostPerShare        = isStock ? Math.Round(CseFees.CostPerShare(h.AverageBuyPrice), 4) : null,
            BreakEvenPrice      = isStock ? Math.Round(CseFees.BreakEvenPrice(h.AverageBuyPrice), 4) : null,
            CurrentPrice        = currentPrice,
            PreviousClose       = prevClose,
            DayChange           = Math.Round(dayChange, 4),
            DayChangePercent    = prevClose > 0 ? Math.Round(dayChange / prevClose * 100, 2) : 0,
            DayProfitLoss       = Math.Round(h.Quantity * dayChange, 4),
            CurrentValue        = Math.Round(currentValue, 4),
            WeightPercent       = portfolioValue > 0 ? Math.Round(currentValue / portfolioValue * 100, 2) : 0,
            ProfitLoss          = Math.Round(pnl, 4),
            ProfitLossPercent   = Math.Round(pnlPct, 2),
            ShareVolume         = act?.ShareVolume,
            TradeVolume         = act?.TradeVolume,
            Turnover            = act?.Turnover,
            Notes               = h.Notes
        };
    }

    private static PortfolioSummaryDto ToSummaryDto(Portfolio p, Valuation v, FxRates fx)
    {
        var toLkr = fx.Rate(p.BaseCurrency, "LKR");
        return new()
        {
        Id                     = p.Id,
        Name                   = p.Name,
        Type                   = p.Type.ToString(),
        AssetClass             = AssetClassRegistry.For(p.Type).Key,
        RateToLkr              = toLkr,
        RateToUsdt             = fx.Rate(p.BaseCurrency, "USDT"),
        TotalValueLkr          = Math.Round(v.Value * toLkr, 2),
        TodayProfitLossLkr     = Math.Round(v.TodayProfitLoss * toLkr, 2),
        BaseCurrency           = p.BaseCurrency,
        Description            = p.Description,
        TotalValue             = Math.Round(v.Value, 4),
        HoldingsValue          = Math.Round(v.HoldingsValue, 4),
        CashBalance            = Math.Round(v.Cash, 4),
        TotalProfitLoss        = Math.Round(v.ProfitLoss, 4),
        TotalProfitLossPercent = Math.Round(v.ProfitLossPercent, 2),
        TodayProfitLoss        = Math.Round(v.TodayProfitLoss, 4),
        TodayProfitLossPercent = Math.Round(v.TodayProfitLossPercent, 2),
        HoldingCount           = p.Holdings.Count,
        CreatedAt              = p.CreatedAt
        };
    }

    private static PortfolioDetailDto ToDetailDto(
        Portfolio portfolio, List<HoldingDto> holdings, Valuation v, decimal realizedProfitLoss)
        => new()
        {
            Id                     = portfolio.Id,
            Name                   = portfolio.Name,
            Type                   = portfolio.Type.ToString(),
            AssetClass             = AssetClassRegistry.For(portfolio.Type).Key,
            BaseCurrency           = portfolio.BaseCurrency,
            Description            = portfolio.Description,
            TotalValue             = Math.Round(v.Value, 4),
            HoldingsValue          = Math.Round(v.HoldingsValue, 4),
            CashBalance            = Math.Round(v.Cash, 4),
            RealizedProfitLoss     = Math.Round(realizedProfitLoss, 4),
            TotalCost              = Math.Round(v.Cost, 4),
            TotalProfitLoss        = Math.Round(v.ProfitLoss, 4),
            TotalProfitLossPercent = Math.Round(v.ProfitLossPercent, 2),
            TodayProfitLoss        = Math.Round(v.TodayProfitLoss, 4),
            TodayProfitLossPercent = Math.Round(v.TodayProfitLossPercent, 2),
            CreatedAt              = portfolio.CreatedAt,
            Holdings               = holdings
        };
}
