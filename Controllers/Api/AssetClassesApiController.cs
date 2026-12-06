using dotnetApp.Application.Services.Assets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Api;

/// <summary>
/// The asset classes a portfolio can be (stocks, crypto, gold &amp; silver, forex): base currencies,
/// units, default fee and — for metals / forex — the instruments that can be held. Drives the
/// "new portfolio" and "trade" forms so the UI needs no hard-coded list.
///   GET /api/asset-classes
/// </summary>
[ApiController]
[Route("api/asset-classes")]
[Authorize]
public class AssetClassesApiController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(AssetClassRegistry.Classes.Select(c => new
    {
        type = c.Type.ToString(),
        key = c.Key,
        label = c.Label,
        holdingAssetType = c.HoldingAssetType.ToString(),
        defaultBaseCurrency = c.DefaultBaseCurrency,
        baseCurrencies = c.BaseCurrencies,
        quantityUnit = c.QuantityUnit,
        defaultFeeRate = c.DefaultFeeRate,
        priceSource = c.PriceSource,
        instruments = c.Instruments.Select(i => new { symbol = i.Symbol, name = i.Name, unit = i.Unit }),
        gramsPerTroyOunce = c.Type == PortfolioType.Metals ? AssetClassRegistry.GramsPerTroyOunce : (decimal?)null,
    }));
}
