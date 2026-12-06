public class Candle
{
    public string Symbol { get; set; } = "";
    public DateTime OpenTime { get; set; }
    public DateTime CloseTime { get; set; }

    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }

    public decimal Volume { get; set; }

    /// <summary>Traded value in the quote asset (USDT for …USDT pairs). 0 where the source doesn't provide it.</summary>
    public decimal QuoteVolume { get; set; }
}