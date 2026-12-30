namespace dotnetApp.Application.Services.Recommendations;

/// <summary>
/// Settings for CSE recommendations, bound from the "Recommendations" config section. Every value can be
/// changed without a code change, e.g. the environment variable <c>Recommendations__MinDividendYieldPercent=7</c>.
/// Changing a rule should also change <see cref="RuleVersion"/>, so old and new picks are scored apart.
/// </summary>
public sealed class RecommendationOptions
{
    public const string Section = "Recommendations";

    /// <summary>Master switch for the job (picks, grading and alerts).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Saved on every pick; the scoreboard keeps versions apart.</summary>
    public string RuleVersion { get; set; } = "v1";

    // ── Liquidity filter ─────────────────────────────────────────────────────

    /// <summary>Sessions looked at for the liquidity filter.</summary>
    public int LiquidityWindowSessions { get; set; } = 60;

    /// <summary>The stock must have traded on at least this share of those sessions.</summary>
    public decimal MinTradedDaysPercent { get; set; } = 80m;

    /// <summary>Median daily turnover (LKR) over those sessions must be at least this.</summary>
    public decimal MinMedianTurnoverLkr { get; set; } = 2_000_000m;

    /// <summary>The suggested position stays under this share of average daily turnover.</summary>
    public decimal MaxPositionPercentOfTurnover { get; set; } = 5m;

    // ── How many picks ───────────────────────────────────────────────────────

    /// <summary>New short-term trade picks per session (halved when the ASPI is below its 50-day average).</summary>
    public int MaxTradePicksPerDay { get; set; } = 5;

    /// <summary>New long-term hold picks per session.</summary>
    public int MaxLongTermPicksPerDay { get; set; } = 3;

    /// <summary>Open picks allowed in one sector, when the sector is known.</summary>
    public int MaxOpenPicksPerSector { get; set; } = 2;

    /// <summary>Lowest score (0–100) for a trade pick.</summary>
    public int MinScoreForTrade { get; set; } = 60;

    // ── Prices ───────────────────────────────────────────────────────────────

    /// <summary>Smallest gain at the target worth a trade, after the 1.12% fee on each side, in %.</summary>
    public decimal MinNetGainPercent { get; set; } = 3m;

    /// <summary>The target must be at least this many times as far above the buy price as the stop is below it.</summary>
    public decimal MinRewardToRisk { get; set; } = 2m;

    /// <summary>Largest stop-loss distance below the buy price for trades, in %.</summary>
    public decimal MaxStopTradePercent { get; set; } = 10m;

    /// <summary>Largest stop-loss distance below the buy price for long-term holds, in % (checked on weekly closes).</summary>
    public decimal MaxStopHoldPercent { get; set; } = 20m;

    /// <summary>A trade's buy price may be reached within this many sessions, then the pick is Missed.</summary>
    public int BuyWithinSessions { get; set; } = 10;

    /// <summary>A trade is closed at the close after this many sessions held.</summary>
    public int TradeMaxHoldSessions { get; set; } = 40;

    /// <summary>A long-term hold's buy price may be reached within this many sessions.</summary>
    public int HoldBuyWithinSessions { get; set; } = 20;

    /// <summary>Longest long-term hold, in years.</summary>
    public int HoldYears { get; set; } = 5;

    /// <summary>
    /// Prices are rounded down to this step. Check against CSE's current price-step rules: they aren't
    /// in the code, so 0.10 LKR is an assumption.
    /// </summary>
    public decimal PriceStep { get; set; } = 0.10m;

    // ── Long-term holds ──────────────────────────────────────────────────────

    /// <summary>Lowest dividend yield for a long-term hold, in %. The market's own yield is also required.</summary>
    public decimal MinDividendYieldPercent { get; set; } = 6m;

    /// <summary>Dividends must have been paid in each of this many past 12-month periods, with no cut.</summary>
    public int MinDividendYears { get; set; } = 3;

    /// <summary>Highest interest-bearing debt ÷ equity for a long-term hold.</summary>
    public decimal MaxDebtToEquity { get; set; } = 1.5m;

    /// <summary>P/E and P/BV may be at most this many times the market's.</summary>
    public decimal MaxValuationToMarket { get; set; } = 1.5m;

    // ── Grading ──────────────────────────────────────────────────────────────

    /// <summary>Holding reviews are graded this many sessions after they were made.</summary>
    public int ReviewGradeAfterSessions { get; set; } = 20;

    /// <summary>Withholding tax on dividends (matches the income report's default).</summary>
    public decimal DividendTaxRate { get; set; } = 0.15m;

    /// <summary>A one-day move bigger than this (%) is treated as a possible split, bonus or rights issue.</summary>
    public decimal CorporateActionMovePercent { get; set; } = 35m;

    /// <summary>Send push and Telegram alerts on saved picks (to users with holding alerts on).</summary>
    public bool Alerts { get; set; } = true;
}
