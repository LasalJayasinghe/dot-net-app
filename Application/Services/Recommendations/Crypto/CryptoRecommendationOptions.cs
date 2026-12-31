namespace dotnetApp.Application.Services.Recommendations.Crypto;

/// <summary>
/// Settings for crypto recommendations, bound from the "CryptoRecommendations" config section. Every value
/// can be changed without a code change, e.g. the environment variable
/// <c>CryptoRecommendations__MinMedianQuoteVolume=10000000</c>. Changing a rule should also change
/// <see cref="RuleVersion"/>, so old and new picks are scored apart.
/// </summary>
public sealed class CryptoRecommendationOptions
{
    public const string Section = "CryptoRecommendations";

    /// <summary>Master switch for the job (picks, grading and alerts).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Saved on every pick; the scoreboard keeps versions apart.</summary>
    public string RuleVersion { get; set; } = "c1";

    // ── Which coins ──────────────────────────────────────────────────────────

    /// <summary>Every Binance spot pair quoted in this asset is looked at.</summary>
    public string QuoteAsset { get; set; } = "USDT";

    /// <summary>
    /// Never picked: stablecoins, fiat, wrapped and gold tokens (same list as the adaptive grid). Leveraged
    /// tokens (…UP / …DOWN) and tokens that trade only against USDT (tokenized equities, pegged tokens) are
    /// left out as well.
    /// </summary>
    public string[] ExcludeBases { get; set; } =
    [
        "USDC", "FDUSD", "TUSD", "USDP", "DAI", "BUSD", "EUR", "AEUR", "EURI", "USD1", "XUSD", "USDE", "PYUSD", "RLUSD",
        "BFUSD", "USDS", "RWUSD", "WBTC", "WBETH", "BETH", "PAXG", "XAUT",
    ];

    /// <summary>Most pairs downloaded per run, busiest first (a safety cap on Binance requests).</summary>
    public int MaxCoinsScanned { get; set; } = 400;

    /// <summary>Daily candles downloaded per coin.</summary>
    public int HistoryDays { get; set; } = 200;

    /// <summary>A coin needs at least this many daily candles (newly listed coins tend to bleed).</summary>
    public int MinHistoryDays { get; set; } = 120;

    // ── Liquidity filter ─────────────────────────────────────────────────────

    /// <summary>Days looked at for the liquidity filter.</summary>
    public int LiquidityWindowDays { get; set; } = 30;

    /// <summary>Median daily traded value (USDT) over those days must be at least this.</summary>
    public decimal MinMedianQuoteVolume { get; set; } = 5_000_000m;

    /// <summary>The suggested position stays under this share of median daily traded value, in %.</summary>
    public decimal MaxPositionPercentOfVolume { get; set; } = 1m;

    // ── How many picks ───────────────────────────────────────────────────────

    /// <summary>New picks per day (halved when Bitcoin is below its 50-day average).</summary>
    public int MaxPicksPerDay { get; set; } = 5;

    /// <summary>Most picks waiting or bought on paper at once.</summary>
    public int MaxOpenPicks { get; set; } = 20;

    /// <summary>Lowest score (0–100) for a pick.</summary>
    public int MinScore { get; set; } = 60;

    // ── Prices and costs ─────────────────────────────────────────────────────

    /// <summary>Binance spot fee on each side, in % (0.1% without BNB discount or VIP level).</summary>
    public decimal FeePercentPerSide { get; set; } = 0.1m;

    /// <summary>Allowance for the price moving against the order on each side, in %.</summary>
    public decimal SlippagePercentPerSide { get; set; } = 0.05m;

    /// <summary>Smallest gain at the target worth a pick, after fees and slippage on both sides, in %.</summary>
    public decimal MinNetGainPercent { get; set; } = 5m;

    /// <summary>The target must be at least this many times as far above the buy price as the stop is below it.</summary>
    public decimal MinRewardToRisk { get; set; } = 2m;

    /// <summary>The target is at most this many times the risk above the buy price.</summary>
    public decimal MaxRewardToRisk { get; set; } = 3m;

    /// <summary>Largest stop-loss distance below the buy price, in %.</summary>
    public decimal MaxStopPercent { get; set; } = 15m;

    /// <summary>The stop sits this many daily ATRs below the buy price (then capped by <see cref="MaxStopPercent"/>).</summary>
    public decimal StopAtr { get; set; } = 2m;

    /// <summary>The buy price may be reached within this many days, then the pick is Missed.</summary>
    public int BuyWithinDays { get; set; } = 7;

    /// <summary>A pick is closed at the daily close after this many days held.</summary>
    public int MaxHoldDays { get; set; } = 30;

    /// <summary>A one-day move bigger than this (%) in the last <see cref="PumpLookbackDays"/> days means no pick (pump or crash).</summary>
    public decimal PumpMovePercent { get; set; } = 35m;

    public int PumpLookbackDays { get; set; } = 14;

    // ── Schedule ─────────────────────────────────────────────────────────────

    /// <summary>Minutes after 00:00 UTC (when Binance's daily candle closes) before the day's run.</summary>
    public int RunAfterUtcMinutes { get; set; } = 10;

    /// <summary>Send push and Telegram alerts on saved picks (to users with holding alerts on).</summary>
    public bool Alerts { get; set; } = true;
}
