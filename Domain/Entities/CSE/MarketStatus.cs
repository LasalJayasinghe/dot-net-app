public class MarketStatus
{
    public int Id { get; set; }
    public bool IsTradingDay { get; set; }
    public bool IsOpen { get; set; }
    public TimeOnly OpenTime { get; set; } = dotnetApp.Domain.Common.CseSession.Open;
    public TimeOnly CloseTime { get; set; } = dotnetApp.Domain.Common.CseSession.Close;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}