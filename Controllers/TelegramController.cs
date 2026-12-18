using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers;

[ApiController]
[Route("api/[controller]")]
public class TelegramController : ControllerBase
{
    private readonly TelegramService _telegramService;
    private readonly StockService _stockService;
    private readonly IConfiguration _config;
    private readonly ILogger<TelegramController> _logger;

    public TelegramController(
        TelegramService telegramService,
        StockService stockService,
        IConfiguration config,
        ILogger<TelegramController> logger)
    {
        _telegramService = telegramService;
        _stockService = stockService;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Telegram bot webhook. Anyone on the internet can POST here, so a request is only accepted when it
    /// carries the secret Telegram was given in setWebhook (secret_token), which Telegram echoes back in
    /// X-Telegram-Bot-Api-Secret-Token. Without Telegram:WebhookSecret configured the webhook is off:
    /// an open endpoint would let anyone make the bot message arbitrary chats.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Post([FromBody] JsonElement value)
    {
        var expected = _config["Telegram:WebhookSecret"];
        if (string.IsNullOrWhiteSpace(expected))
        {
            _logger.LogWarning("Telegram webhook called but Telegram:WebhookSecret is not configured; ignoring");
            return NotFound();
        }

        var given = Request.Headers["X-Telegram-Bot-Api-Secret-Token"].FirstOrDefault() ?? "";
        // Hashed first so the comparison is constant-time regardless of length.
        if (!CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(given)),
                SHA256.HashData(Encoding.UTF8.GetBytes(expected))))
            return Unauthorized();

        if (!value.TryGetProperty("message", out var message))
            return Ok();

        if (!message.TryGetProperty("text", out var textProp))
            return Ok();

        var text = textProp.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return Ok();

        long chatId = message.GetProperty("chat").GetProperty("id").GetInt64();

        text = text.Trim().ToUpper();
        var parts = text.Split('-', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length != 2)
        {
            await _telegramService.SendMessageAsync(
                chatId,
                "Invalid format. Use: SYMBOL-LIMIT (example: AAPL-150)"
            );
            return Ok();
        }

        var symbol = parts[0];
        var limitValue = parts[1];


        var dataObj = await _stockService.GetStockDataAsync(symbol +".N0000");

        if (dataObj == null)
        {
            await _telegramService.SendMessageAsync(chatId, "Stock not found.");
            return Ok();
        }

        var json = JsonSerializer.Serialize(dataObj);
        var data = JsonNode.Parse(json);

        var result = new
        {
            symbol = data?["reqSymbolInfo"]?["symbol"]?.GetValue<string>(),
            lastTradedPrice = data?["reqSymbolInfo"]?["lastTradedPrice"]?.GetValue<decimal?>()
        };

        await _telegramService.SendMessageAsync(
            chatId,
            $"{result.symbol} last traded price: {result.lastTradedPrice}"
        );

        return Ok();
    }

}