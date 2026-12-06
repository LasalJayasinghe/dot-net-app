using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace dotnetApp.Controllers.Agent;

/// <summary>
/// Guards the read-only agent endpoints with their own API key (config <c>Agent:ApiKey</c>, env <c>Agent__ApiKey</c>),
/// separate from user logins. Sent as <c>Authorization: Bearer &lt;key&gt;</c> or <c>X-Agent-Key: &lt;key&gt;</c>.
/// With no key configured the endpoints don't exist (404). Keys shorter than 32 characters are refused.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class AgentKeyAttribute : Attribute, IAuthorizationFilter
{
    public const int MinKeyLength = 32;

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var config = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var expected = config["Agent:ApiKey"];
        if (string.IsNullOrWhiteSpace(expected) || expected.Length < MinKeyLength)
        {
            context.Result = new NotFoundResult();
            return;
        }

        var headers = context.HttpContext.Request.Headers;
        string? given = headers["X-Agent-Key"].FirstOrDefault();
        var auth = headers.Authorization.FirstOrDefault();
        if (given is null && auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            given = auth["Bearer ".Length..].Trim();

        if (given is null || !Same(given, expected))
            context.Result = new UnauthorizedObjectResult(new { message = "Missing or invalid agent key." });
    }

    /// <summary>Constant-time comparison of the keys' hashes (no length or prefix timing leak).</summary>
    private static bool Same(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
}
