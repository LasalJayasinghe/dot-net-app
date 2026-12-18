// ─────────────────────────────────────────────────────────────────────────────
// Request DTOs
// ─────────────────────────────────────────────────────────────────────────────

public class CreatePortfolioRequest
{
    public string Name { get; set; } = null!;
    public PortfolioType Type { get; set; }         // Stocks, Crypto, Metals or Forex (see GET api/asset-classes)
    public string BaseCurrency { get; set; } = "LKR"; // one of the class's BaseCurrencies (LKR / USDT / USD)
    public string? Description { get; set; }
}

public class UpdatePortfolioRequest
{
    public string? Name { get; set; }
    public string? Description { get; set; }
}

public class AddHoldingRequest
{
    public string Symbol { get; set; } = null!;      // "ABAN.N0000" or "BTCUSDT"
    public decimal Quantity { get; set; }
    public decimal AverageBuyPrice { get; set; }     // In portfolio BaseCurrency
    public string? Notes { get; set; }
}

// ─────────────────────────────────────────────────────────────────────────────
// Response DTOs
// ─────────────────────────────────────────────────────────────────────────────

public class HoldingDto
{
    public int Id { get; set; }
    public string Symbol { get; set; } = null!;
    public string? Name { get; set; }                 // Company name (CSE stocks)
    public string AssetType { get; set; } = null!;    // "Stock", "Crypto", "Metal" or "Currency"
    public decimal Quantity { get; set; }
    public decimal AverageBuyPrice { get; set; }
    /// <summary>Cost per share incl. the 1.12% buy fee: AverageBuyPrice × 1.0112. Null for crypto.</summary>
    public decimal? CostPerShare { get; set; }
    /// <summary>
    /// Break-even selling price (ATrad formula): (buy value + 1.12% buy fees) / (qty × (1 − 1.12% sell fees)).
    /// Null for crypto.
    /// </summary>
    public decimal? BreakEvenPrice { get; set; }
    public decimal CurrentPrice { get; set; }
    /// <summary>Previous session close (CSE) or 24h open (crypto).</summary>
    public decimal PreviousClose { get; set; }
    public decimal DayChange { get; set; }            // CurrentPrice - PreviousClose
    public decimal DayChangePercent { get; set; }
    public decimal DayProfitLoss { get; set; }        // Quantity * DayChange
    public decimal CurrentValue { get; set; }         // Quantity * CurrentPrice
    public decimal WeightPercent { get; set; }        // CurrentValue / portfolio value
    public decimal ProfitLoss { get; set; }           // Stocks: after buy + sell charges (0 at BreakEvenPrice)
    public decimal ProfitLossPercent { get; set; }
    // Today's market activity for the security (CSE stocks; null until the first tradeSummary poll)
    public long? ShareVolume { get; set; }
    public long? TradeVolume { get; set; }
    public decimal? Turnover { get; set; }
    public string? Notes { get; set; }
}

public class PortfolioDetailDto
{
    public int Id { get; set; }
    public string Name { get; set; } = null!;
    public string Type { get; set; } = null!;         // "Stocks", "Crypto", "Metals" or "Forex"
    /// <summary>Asset-class key from the registry: "stocks", "crypto", "metals" or "forex".</summary>
    public string AssetClass { get; set; } = null!;
    public string BaseCurrency { get; set; } = null!;
    public string? Description { get; set; }
    public decimal TotalValue { get; set; }           // Holdings' current value + cash
    public decimal HoldingsValue { get; set; }        // Sum of all holding CurrentValues
    public decimal CashBalance { get; set; }          // Uninvested cash in BaseCurrency
    public decimal RealizedProfitLoss { get; set; }   // Sum of realised P/L from recorded sells
    public decimal TotalCost { get; set; }            // Sum of Quantity * AverageBuyPrice (+ 1.12% buy fees for stocks)
    public decimal TotalProfitLoss { get; set; }
    public decimal TotalProfitLossPercent { get; set; }
    public decimal TodayProfitLoss { get; set; }      // Sum of holdings' DayProfitLoss
    public decimal TodayProfitLossPercent { get; set; } // vs the portfolio's previous-close value
    public DateTime CreatedAt { get; set; }
    public List<HoldingDto> Holdings { get; set; } = new();
}

public class CurrencyExchangeRateDto
{
    public string FromCurrency { get; set; } = string.Empty;
    public string ToCurrency { get; set; } = string.Empty;
    public decimal Rate { get; set; }
    public DateTime LastUpdated { get; set; }
}

/// <summary>What a broker-report sync changed (POST /api/portfolios/{id}/sync-file).</summary>
public class PortfolioSyncResultDto
{
    /// <summary>Rows read from the file (kept for existing clients).</summary>
    public int Count { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Removed { get; set; }
    public int Unchanged { get; set; }
    public List<PortfolioSyncChangeDto> Changes { get; set; } = new();
}

public class PortfolioSyncChangeDto
{
    public string Symbol { get; set; } = null!;
    /// <summary>"Added", "Bought", "Reduced", "AverageCorrected" or "Removed".</summary>
    public string Action { get; set; } = null!;
    public decimal? OldQuantity { get; set; }
    public decimal? NewQuantity { get; set; }
    public decimal? OldAverage { get; set; }
    public decimal? NewAverage { get; set; }
}

public class ParsedHoldingDto
{
    public string Symbol { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal AverageBuyPrice { get; set; }
}

public class PortfolioSummaryDto
{
    public int Id { get; set; }
    public string Name { get; set; } = null!;
    public string Type { get; set; } = null!;
    /// <summary>Asset-class key from the registry: "stocks", "crypto", "metals" or "forex".</summary>
    public string AssetClass { get; set; } = null!;
    public string BaseCurrency { get; set; } = null!;
    public string? Description { get; set; }
    public decimal TotalValue { get; set; }           // Native currency total: holdings + cash
    /// <summary>Base currency → LKR / USDT at the rates used for this response (1 when already in it).</summary>
    public decimal RateToLkr { get; set; }
    public decimal RateToUsdt { get; set; }
    public decimal TotalValueLkr { get; set; }
    public decimal TodayProfitLossLkr { get; set; }
    public decimal HoldingsValue { get; set; }
    public decimal CashBalance { get; set; }
    public decimal TotalProfitLoss { get; set; }
    public decimal TotalProfitLossPercent { get; set; }
    public decimal TodayProfitLoss { get; set; }
    public decimal TodayProfitLossPercent { get; set; }
    public int HoldingCount { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class NetWorthOverviewDto
{
    public decimal TotalNetWorthLkr { get; set; }
    public decimal TotalNetWorthUsdt { get; set; }
    public decimal TotalProfitLossLkr { get; set; }
    public decimal TotalProfitLossUsdt { get; set; }
    public decimal TotalCashLkr { get; set; }         // Uninvested cash across all portfolios, in LKR
    public decimal TotalCostLkr { get; set; }         // What the holdings cost (unrealised P/L is measured against it)
    public decimal TodayProfitLossLkr { get; set; }
    public decimal TodayProfitLossUsdt { get; set; }
    public decimal TodayProfitLossPercent { get; set; } // vs yesterday's net worth
    public decimal UsdtToLkrRate { get; set; }        // Binance P2P
    public decimal LkrToUsdtRate { get; set; }
    public decimal UsdToLkrRate { get; set; }         // Official (Yahoo LKR=X); P2P USDT rate when unavailable
    /// <summary>Net worth split by asset class (stocks, crypto, metals, forex), largest first.</summary>
    public List<AssetClassAllocationDto> Allocation { get; set; } = new();
    public List<PortfolioSummaryDto> Portfolios { get; set; } = new();
}

public class AssetClassAllocationDto
{
    public string AssetClass { get; set; } = null!;   // registry key
    public string Label { get; set; } = null!;        // "Gold & Silver"
    public decimal ValueLkr { get; set; }             // holdings + cash
    public decimal CashLkr { get; set; }
    public decimal ProfitLossLkr { get; set; }
    public decimal TodayProfitLossLkr { get; set; }
    public decimal Percent { get; set; }              // of total net worth
    public int PortfolioCount { get; set; }
    public int HoldingCount { get; set; }
}

// ─────────────────────────────────────────────────────────────────────────────
// Snapshot history (portfolio value over time)
// ─────────────────────────────────────────────────────────────────────────────

public class PortfolioHistoryPointDto
{
    public DateTime CapturedAt { get; set; }          // UTC: top of the hour, or a quarter-hour for Stocks portfolios
    public decimal ValueLkr { get; set; }
    public decimal ValueUsdt { get; set; }
    public decimal ProfitLossLkr { get; set; }
    public decimal ProfitLossUsdt { get; set; }
    /// <summary>
    /// Stocks portfolios, daily ranges only: what the starting value would be worth had it tracked the
    /// ASPI instead (start value × ASPI close that day ÷ ASPI close on the first day). Null otherwise.
    /// </summary>
    public decimal? BenchmarkLkr { get; set; }
}

public class PortfolioHistoryDto
{
    public string Range { get; set; } = "1M";         // 1D, 1W, 1M, 3M, 1Y, ALL
    public int? PortfolioId { get; set; }             // null = aggregated net worth
    public string Interval { get; set; } = "hour";    // "hour", "15min" (Stocks portfolios) or "day" (down-sampled)
    /// <summary>
    /// True for a Stocks (CSE) portfolio: points are captured only while the CSE is open
    /// (09:30–14:30 Colombo, weekdays), so consecutive points can be a night or a weekend apart.
    /// </summary>
    public bool MarketHours { get; set; }
    /// <summary>"ASPI" when the points carry <see cref="PortfolioHistoryPointDto.BenchmarkLkr"/>, else null.</summary>
    public string? Benchmark { get; set; }
    /// <summary>The benchmark's own change over the range, in percent (compare with ChangePercent).</summary>
    public decimal? BenchmarkChangePercent { get; set; }
    public decimal StartValueLkr { get; set; }
    public decimal EndValueLkr { get; set; }
    public decimal ChangeLkr { get; set; }
    public decimal ChangePercent { get; set; }
    public List<PortfolioHistoryPointDto> Points { get; set; } = new();
}

// ─────────────────────────────────────────────────────────────────────────────
// Portfolio insights (signals + upcoming dividends for held stocks)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Rule-based signals for one CSE holding, from its ~1 year of daily CSE prices.</summary>
public class HoldingSignalsDto
{
    public string Symbol { get; set; } = null!;
    public int Sessions { get; set; }                 // daily bars used
    public string Trend { get; set; } = "INSUFFICIENT_DATA"; // UPTREND | DOWNTREND | MIXED | INSUFFICIENT_DATA
    public decimal? Sma50 { get; set; }
    public decimal? Sma200 { get; set; }
    public decimal? Rsi14 { get; set; }
    public string? RsiState { get; set; }             // OVERBOUGHT (>=70) | OVERSOLD (<=30) | null
    public decimal? High52w { get; set; }
    public decimal? Low52w { get; set; }
    public decimal? RangePosition { get; set; }       // 0 = at 52w low, 100 = at 52w high
    public bool NearHigh52w { get; set; }             // within 5% of the 52-week high
    public bool NearLow52w { get; set; }              // within 5% of the 52-week low
    public decimal? VolumeRatio { get; set; }         // last session volume / 20-session average
    public bool VolumeSpike { get; set; }             // VolumeRatio >= 2
}

public class HoldingDividendDto
{
    public string Symbol { get; set; } = null!;
    public string? CompanyName { get; set; }
    public decimal DividendPerShare { get; set; }
    public decimal Quantity { get; set; }
    public decimal ExpectedPayout { get; set; }       // Quantity * DividendPerShare (before tax)
    public DateTime RecordDate { get; set; }
    public DateTime? PaymentDate { get; set; }
    public string? PaymentDateRaw { get; set; }
    public string? FinancialYear { get; set; }
}

public class PortfolioInsightsDto
{
    public int PortfolioId { get; set; }
    public DateTime GeneratedAt { get; set; }
    public List<HoldingSignalsDto> Signals { get; set; } = new();
    public List<HoldingDividendDto> UpcomingDividends { get; set; } = new();
    public decimal ExpectedDividendIncome { get; set; }
}

// ─────────────────────────────────────────────────────────────────────────────
// Trades, cash and the transaction ledger
// ─────────────────────────────────────────────────────────────────────────────

public class TradeRequest
{
    /// <summary>"Buy" or "Sell".</summary>
    public string Side { get; set; } = "Buy";
    public string Symbol { get; set; } = null!;
    public decimal Quantity { get; set; }

    /// <summary>Trade price per unit in the portfolio's base currency, before fees.</summary>
    public decimal Price { get; set; }

    /// <summary>
    /// Crypto only: the exchange fee in USDT (defaults to 0.1% of the trade). CSE trades always use the
    /// standard 1.12% charges so cash and P/L match the rest of the app.
    /// </summary>
    public decimal? Fees { get; set; }

    /// <summary>
    /// Buy: pay from the cash balance (false = record a position you already had, cash untouched).
    /// Sell: add the proceeds to cash.
    /// </summary>
    public bool UseCash { get; set; } = true;

    public string? Notes { get; set; }
}

public class CashRequest
{
    /// <summary>"Deposit", "Withdraw" or "Set" (correct the balance to match the broker).</summary>
    public string Action { get; set; } = "Deposit";
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
}

public class UpdateHoldingRequest
{
    public decimal Quantity { get; set; }
    public decimal AverageBuyPrice { get; set; }
    public string? Notes { get; set; }
}

public class PortfolioTransactionDto
{
    public int Id { get; set; }
    public string Type { get; set; } = null!;
    public string? Symbol { get; set; }
    public decimal? Quantity { get; set; }
    public decimal? Price { get; set; }
    public decimal Fees { get; set; }
    public decimal CashChange { get; set; }
    public decimal CashBalanceAfter { get; set; }
    public decimal? RealizedProfitLoss { get; set; }
    public string? Notes { get; set; }
    public DateTime ExecutedAt { get; set; }
}
