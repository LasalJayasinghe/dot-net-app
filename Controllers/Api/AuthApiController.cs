using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Claims;
using Google.Apis.Auth;

using dotnetApp.Application.Dtos;
using dotnetApp.Application.Interface;
using dotnetApp.Infrastructure.Data;

namespace dotnetApp.Controllers.Api;

[ApiController]
[Route("api/auth")]
[EnableRateLimiting(RateLimitPolicies.Auth)]
public class AuthController : ControllerBase
{
    /// <summary>Wrong codes allowed per email and purpose before every open code for it is cancelled.</summary>
    private const int MaxOtpAttempts = 5;

    /// <summary>Minimum gap between two codes sent to the same address (stops using us to flood an inbox).</summary>
    private static readonly TimeSpan OtpResendCooldown = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(7);

    /// <summary>Length of a raw refresh token: base64 of 64 random bytes (TokenService.GenerateRefreshToken).</summary>
    private const int RawRefreshTokenLength = 88;

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly TokenService _tokenService;
    private readonly ProfileRepository _profileRepository;
    private readonly AppDbContext _context;
    private readonly IBrevoEmailService _brevoEmailService;
    private readonly IConfiguration _configuration;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        TokenService tokenService,
        ProfileRepository profileRepository,
        AppDbContext context,
        IBrevoEmailService brevoEmailService,
        IConfiguration configuration,
        IMemoryCache cache,
        ILogger<AuthController> logger)
    {
        _userManager = userManager;
        _tokenService = tokenService;
        _profileRepository = profileRepository;
        _context = context;
        _brevoEmailService = brevoEmailService;
        _configuration = configuration;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Creates a refresh token for the user and stores only its hash (see TokenService.HashRefreshToken).
    /// The raw token goes back to the client once and is never kept server-side.
    /// </summary>
    private async Task<(string? Token, IdentityResult Result)> IssueRefreshTokenAsync(ApplicationUser user)
    {
        var refreshToken = _tokenService.GenerateRefreshToken();
        user.RefreshToken = TokenService.HashRefreshToken(refreshToken);
        user.RefreshTokenExpiry = DateTime.UtcNow.Add(RefreshTokenLifetime);
        var result = await _userManager.UpdateAsync(user);
        return (result.Succeeded ? refreshToken : null, result);
    }


    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginDto model)
    {
        // The username is logged so a reported failure can be correlated; the password never is.
        var username = model?.Username;

        try
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(model!.Password))
            {
                _logger.LogWarning("Login rejected: username or password was empty");
                return Unauthorized("Invalid credentials");
            }

            var user = await _userManager.FindByNameAsync(username);
            if (user == null)
            {
                _logger.LogWarning("Login failed for {Username}: no matching user", username);
                return Unauthorized("Invalid credentials");
            }

            // Checked before the password, so guessing stops working while the account is locked.
            if (await _userManager.IsLockedOutAsync(user))
            {
                _logger.LogWarning("Login rejected for {Username} ({UserId}): account is locked out", username, user.Id);
                return Unauthorized(new { message = "Too many failed sign-in attempts. Try again in 15 minutes." });
            }

            var profile = await _profileRepository.GetProfileByUserIdAsync(user.Id, CancellationToken.None);
            if (profile == null)
            {
                _logger.LogWarning("Login failed for {Username} ({UserId}): no profile row", username, user.Id);
                return Unauthorized("Invalid credentials");
            }

            var passwordValid = await _userManager.CheckPasswordAsync(user, model.Password);

            if (!passwordValid)
            {
                // Counts toward lockout (5 failures -> 15 minutes, see AddIdentity in Program.cs).
                await _userManager.AccessFailedAsync(user);
                _logger.LogWarning("Login failed for {Username} ({UserId}): incorrect password", username, user.Id);
                return Unauthorized("Invalid credentials");
            }

            await _userManager.ResetAccessFailedCountAsync(user);

            var token = await _tokenService.CreateTokenAsync(user);
            var (refreshToken, result) = await IssueRefreshTokenAsync(user);

            if (!result.Succeeded)
            {
                _logger.LogError(
                    "Login failed for {Username} ({UserId}): refresh token update rejected: {Errors}",
                    username,
                    user.Id,
                    string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Description}")));
                return BadRequest(result.Errors);
            }

            _logger.LogInformation("Login succeeded for {Username} ({UserId})", username, user.Id);

            return Ok(new
            {
                token = token,
                refreshToken = refreshToken,
                firstName = profile.FirstName,
                lastName = profile.LastName,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login threw an unhandled exception for {Username}", username);
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new { message = "Login failed due to a server error." });
        }
    }

    [HttpPost("google-login")]
    public async Task<IActionResult> GoogleLogin([FromBody] GoogleLoginRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.IdToken))
            return BadRequest("ID token is missing.");

        // The signature alone only proves Google issued the token for *some* app; any other site
        // using Google sign-in could replay its visitors' tokens here. Only accept tokens issued to
        // our own client ID (the same value as the dashboard's VITE_GOOGLE_CLIENT_ID).
        var googleClientId = _configuration["Google:ClientId"];
        if (string.IsNullOrWhiteSpace(googleClientId))
        {
            _logger.LogError("Google sign-in attempted but Google:ClientId is not configured");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google sign-in is not configured." });
        }

        GoogleJsonWebSignature.Payload payload;
        try
        {
            payload = await GoogleJsonWebSignature.ValidateAsync(
                request.IdToken,
                new GoogleJsonWebSignature.ValidationSettings { Audience = new[] { googleClientId } });
        }
        catch (InvalidJwtException)
        {
            return Unauthorized("Invalid Google ID token.");
        }

        if (string.IsNullOrEmpty(payload.Email))
            return BadRequest("Google account has no email address.");

        // Accounts are matched by email, so an unverified address could claim someone else's account.
        if (!payload.EmailVerified)
            return Unauthorized(new { message = "Your Google email address is not verified." });

        // Check if user exists
        var user = await _userManager.FindByEmailAsync(payload.Email);
        Profile? profile;

        if (user == null)
        {
            // Create user
            user = new ApplicationUser
            {
                UserName = payload.Email,
                Email = payload.Email,
                EmailConfirmed = true
            };
            
            var createResult = await _userManager.CreateAsync(user);
            if (!createResult.Succeeded)
                return BadRequest("Failed to create user account.");

            // Assign role
            await _userManager.AddToRoleAsync(user, "User");

            // Create profile
            profile = new Profile
            {
                UserId = user.Id,
                FirstName = payload.GivenName ?? "User",
                LastName = payload.FamilyName ?? "",
                Bio = ""
            };
            
            await _profileRepository.AddProfileAsync(profile);
        }
        else
        {
            profile = await _profileRepository.GetProfileByUserIdAsync(user.Id, CancellationToken.None);
        }

        var token = await _tokenService.CreateTokenAsync(user);
        var (refreshToken, _) = await IssueRefreshTokenAsync(user);
        if (refreshToken is null)
        {
            _logger.LogError("Google sign-in for {UserId}: refresh token update rejected", user.Id);
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = "Sign-in failed due to a server error." });
        }

        return Ok(new
        {
            token = token,
            refreshToken = refreshToken,
            firstName = profile?.FirstName ?? payload.GivenName ?? "User",
            lastName = profile?.LastName ?? payload.FamilyName ?? ""
        });
    }

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RefreshToken))
            return Unauthorized();

        var hash = TokenService.HashRefreshToken(request.RefreshToken);
        var token = await _userManager.Users.FirstOrDefaultAsync(u => u.RefreshToken == hash);

        // Tokens issued before hashing was introduced were stored as-is. They rotate to a hashed one on
        // their next use and all expire within 7 days, after which this fallback can be deleted.
        // Only a raw-format token (88 chars) may match directly: a 44-char hash copied out of the
        // database must never work as a token, or hashing them would protect nothing.
        if (token == null && request.RefreshToken.Length == RawRefreshTokenLength)
            token = await _userManager.Users.FirstOrDefaultAsync(u => u.RefreshToken == request.RefreshToken);

        if (token == null || token.RefreshTokenExpiry < DateTime.UtcNow)
            return Unauthorized();

        var user = await _userManager.FindByIdAsync(token.Id);
        if (user == null)
            return Unauthorized();

        var newAccessToken = await _tokenService.CreateTokenAsync(user);
        var (newRefreshToken, updateResult) = await IssueRefreshTokenAsync(user);
        if (!updateResult.Succeeded)
            return BadRequest(updateResult.Errors);

        return Ok(new { token = newAccessToken, accessToken = newAccessToken, refreshToken = newRefreshToken });
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
            return Unauthorized();

        var user = await _userManager.FindByIdAsync(userId);

        if (user == null)
            return NotFound();

        user.RefreshToken = null;
        user.RefreshTokenExpiry = null;

        await _userManager.UpdateAsync(user);

        return Ok();
    }

    [Authorize]
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordDto changePasswordDto, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        var user = await _userManager.FindByIdAsync(userId);

        if (user == null)
            return NotFound(new { message = "User not found" });

        var result = await _userManager.ChangePasswordAsync(user, changePasswordDto.CurrentPassword, changePasswordDto.NewPassword);

        if (!result.Succeeded)
            return BadRequest(new { message = "Current password is incorrect" });

        user.RefreshToken = null;
        user.RefreshTokenExpiry = null;
        await _userManager.UpdateAsync(user);

        return Ok(new { message = "Password changed successfully" });
    }

    [HttpPost("send-otp")]
    [EnableRateLimiting(RateLimitPolicies.Otp)]
    public async Task<IActionResult> SendOtp([FromBody] SendOtpDto request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Email))
            return BadRequest(new { message = "Email is required." });

        var email = request.Email.Trim().ToLower();
        var purpose = request.Purpose ?? "SignUp";

        // Normalise to the exact strings register / reset-password look up.
        if (purpose.Equals("SignUp", StringComparison.OrdinalIgnoreCase)) purpose = "SignUp";
        else if (purpose.Equals("ForgotPassword", StringComparison.OrdinalIgnoreCase)) purpose = "ForgotPassword";
        else return BadRequest(new { message = "Invalid OTP purpose." });

        var cooldownKey = $"otp-sent:{purpose}:{email}";
        if (_cache.TryGetValue(cooldownKey, out _))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = "A code was sent a moment ago. Wait a minute before asking for another." });

        if (purpose == "SignUp")
        {
            var existingUser = await _userManager.FindByEmailAsync(email);
            if (existingUser != null)
                return BadRequest(new { message = "An account with this email already exists. Please sign in." });
        }
        else
        {
            // Same answer whether or not the address is registered, so this endpoint cannot be used to
            // find out who has an account. Unknown addresses simply receive nothing.
            var existingUser = await _userManager.FindByEmailAsync(email);
            if (existingUser == null)
            {
                _logger.LogInformation("Password reset code requested for an unregistered address");
                _cache.Set(cooldownKey, true, OtpResendCooldown);
                return Ok(new { message = "If an account exists for this email, a verification code has been sent." });
            }
        }

        // Invalidate previous active OTPs for this email and purpose
        var oldOtps = await _context.OtpRecords
            .Where(o => o.Email == email && o.Purpose == purpose && !o.IsUsed)
            .ToListAsync();

        foreach (var old in oldOtps)
        {
            old.IsUsed = true;
        }

        // Generate 6-digit OTP code
        var code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

        var otpRecord = new OtpRecord
        {
            Email = email,
            Code = code,
            Purpose = purpose,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            IsUsed = false
        };

        _context.OtpRecords.Add(otpRecord);
        await _context.SaveChangesAsync();
        _cache.Set(cooldownKey, true, OtpResendCooldown);
        _cache.Remove(OtpFailuresKey(purpose, email));

        // Dispatch Email via Brevo
        var emailSent = await _brevoEmailService.SendOtpEmailAsync(email, code, purpose);
        if (!emailSent)
        {
            return StatusCode(500, new { message = "Failed to send verification email. Please try again." });
        }

        return Ok(new
        {
            message = purpose == "ForgotPassword"
                ? "If an account exists for this email, a verification code has been sent."
                : "Verification code sent to your email."
        });
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterWithOtpDto request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(new { message = "Email and password are required." });

        var email = request.Email.Trim().ToLower();
        var otpCode = request.OtpCode?.Trim();

        if (string.IsNullOrWhiteSpace(otpCode))
            return BadRequest(new { message = "Verification code is required." });

        // Validate OTP from Database
        var validOtp = await _context.OtpRecords
            .Where(o => o.Email == email && o.Purpose == "SignUp" && !o.IsUsed && o.ExpiresAt > DateTime.UtcNow && o.Code == otpCode)
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync();

        if (validOtp == null)
            return await RejectOtpAsync("SignUp", email);
        _cache.Remove(OtpFailuresKey("SignUp", email));

        // Mark OTP as used
        validOtp.IsUsed = true;

        // Check if user already exists
        var existingUser = await _userManager.FindByEmailAsync(email);
        if (existingUser != null)
            return BadRequest(new { message = "An account with this email already exists." });

        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true
        };

        var createResult = await _userManager.CreateAsync(user, request.Password);
        if (!createResult.Succeeded)
        {
            var firstErr = createResult.Errors.FirstOrDefault()?.Description ?? "Failed to create user account.";
            return BadRequest(new { message = firstErr });
        }

        await _userManager.AddToRoleAsync(user, "User");

        var profile = new Profile
        {
            UserId = user.Id,
            FirstName = !string.IsNullOrWhiteSpace(request.FirstName) ? request.FirstName : "Trader",
            LastName = !string.IsNullOrWhiteSpace(request.LastName) ? request.LastName : "",
            Bio = ""
        };

        await _profileRepository.AddProfileAsync(profile);
        await _context.SaveChangesAsync();

        var token = await _tokenService.CreateTokenAsync(user);
        var (refreshToken, _) = await IssueRefreshTokenAsync(user);

        return Ok(new
        {
            token = token,
            refreshToken = refreshToken,
            firstName = profile.FirstName,
            lastName = profile.LastName
        });
    }

    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordWithOtpDto request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.NewPassword))
            return BadRequest(new { message = "Email and new password are required." });

        var email = request.Email.Trim().ToLower();
        var otpCode = request.OtpCode?.Trim();

        if (string.IsNullOrWhiteSpace(otpCode))
            return BadRequest(new { message = "Verification code is required." });

        // Validate OTP from Database
        var validOtp = await _context.OtpRecords
            .Where(o => o.Email == email && o.Purpose == "ForgotPassword" && !o.IsUsed && o.ExpiresAt > DateTime.UtcNow && o.Code == otpCode)
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync();

        if (validOtp == null)
            return await RejectOtpAsync("ForgotPassword", email);
        _cache.Remove(OtpFailuresKey("ForgotPassword", email));

        // Mark OTP as used
        validOtp.IsUsed = true;
        await _context.SaveChangesAsync();

        var user = await _userManager.FindByEmailAsync(email);
        if (user == null)
            return BadRequest(new { message = "User account not found." });

        var resetToken = await _userManager.GeneratePasswordResetTokenAsync(user);
        var resetResult = await _userManager.ResetPasswordAsync(user, resetToken, request.NewPassword);

        if (!resetResult.Succeeded)
        {
            var firstErr = resetResult.Errors.FirstOrDefault()?.Description ?? "Failed to reset password.";
            return BadRequest(new { message = firstErr });
        }

        // A reset usually means the old password may be known to someone else: sign out every device.
        user.RefreshToken = null;
        user.RefreshTokenExpiry = null;
        await _userManager.UpdateAsync(user);

        return Ok(new { message = "Password reset successfully. You can now sign in with your new password." });
    }

    private static string OtpFailuresKey(string purpose, string email) => $"otp-fail:{purpose}:{email}";

    /// <summary>
    /// Counts a wrong or expired code. A 6-digit code would otherwise fall to guessing within its
    /// 10 minutes, so after <see cref="MaxOtpAttempts"/> misses every open code for the address is
    /// cancelled and the user has to request a new one.
    /// </summary>
    private async Task<IActionResult> RejectOtpAsync(string purpose, string email)
    {
        var key = OtpFailuresKey(purpose, email);
        var failures = _cache.TryGetValue(key, out int n) ? n + 1 : 1;

        if (failures < MaxOtpAttempts)
        {
            _cache.Set(key, failures, TimeSpan.FromMinutes(15));
            return BadRequest(new { message = "Invalid or expired verification code." });
        }

        _cache.Remove(key);
        await _context.OtpRecords
            .Where(o => o.Email == email && o.Purpose == purpose && !o.IsUsed)
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.IsUsed, true));
        _logger.LogWarning("Cancelled open {Purpose} codes after {Count} wrong attempts", purpose, MaxOtpAttempts);

        return BadRequest(new { message = "Too many incorrect codes. Request a new verification code." });
    }
}

/// <summary>Named rate-limit policies (registered in Program.cs).</summary>
public static class RateLimitPolicies
{
    /// <summary>Sign-in, registration and token endpoints: per client IP.</summary>
    public const string Auth = "auth";

    /// <summary>Sending verification emails: stricter, per client IP.</summary>
    public const string Otp = "otp";
}


public class RefreshRequest
{
    public string RefreshToken { get; set; } = string.Empty;
}

public class GoogleLoginRequest
{
    public string IdToken { get; set; } = string.Empty;
}