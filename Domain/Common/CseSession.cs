using System;

namespace dotnetApp.Domain.Common;

/// <summary>
/// The CSE regular trading session, in Colombo time. One place for the hours, so the market-status
/// row, the AI tool and the portfolio snapshot schedule cannot disagree.
/// </summary>
public static class CseSession
{
    public static readonly TimeOnly Open  = new(9, 30);
    public static readonly TimeOnly Close = new(14, 30);
}
