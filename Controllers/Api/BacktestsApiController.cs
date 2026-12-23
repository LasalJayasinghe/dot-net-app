using dotnetApp.Application.Trading.Backtest;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Api;

/// <summary>
/// Backtests: replay a strategy over past Binance or CSE prices and compare it with buy and hold.
/// Uses the live bots' strategy classes and paper account; nothing is saved.
/// </summary>
[ApiController]
[Route("api/backtests")]
[Authorize]
public class BacktestsApiController : ControllerBase
{
    private readonly BacktestService _backtests;

    public BacktestsApiController(BacktestService backtests) => _backtests = backtests;

    /// <summary>Strategies that can be backtested. <c>market</c> is "crypto" or "cse" (CSE ones need a symbol).</summary>
    [HttpGet("strategies")]
    public IActionResult Strategies() => Ok(BacktestService.Catalog.Select(s => new
    {
        id = s.Id,
        name = s.Name,
        description = s.Description,
        market = s.Market,
        timeframe = s.Timeframe,
        isLive = s.IsLive,
    }));

    [HttpPost("run")]
    public async Task<IActionResult> Run(BacktestRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _backtests.RunAsync(request, ct));
        }
        catch (BacktestException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { message = "Binance didn't return the price history. Try again in a minute." });
        }
    }
}
