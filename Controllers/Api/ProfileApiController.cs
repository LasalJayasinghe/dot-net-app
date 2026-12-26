using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

[ApiController]
[Route("api/profile")]
[Authorize]
public class ProfileApiController : ControllerBase
{
    private readonly ProfileRepository _profileRepository;

    public ProfileApiController(ProfileRepository profileRepository)
    {
        _profileRepository = profileRepository;
    }

    [HttpGet]
    public async Task<IActionResult> GetProfile(CancellationToken cancellationToken)
    {

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        var profile = await _profileRepository.GetProfileByUserIdAsync(userId, cancellationToken);

        if (profile == null)
            return NotFound(new { message = "Profile not found" });

        return Ok(ToDto(profile));
    }

    [HttpPut]
    public async Task<IActionResult> UpdateProfile([FromBody] ProfileDto profileDto, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        var updatedProfile = await _profileRepository.UpdateProfileAsync(userId, profileDto, cancellationToken);

        if (updatedProfile == null)
            return NotFound(new { message = "Profile not found" });

        return Ok(ToDto(updatedProfile));
    }

    [HttpPut]
    [Route("telegram")]
    public async Task<IActionResult> UpdateTelegramId([FromBody] UpdateTelegramIdDto telegramIdDto, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        var updatedProfile = await _profileRepository.UpdateTelegramIdAsync(userId, telegramIdDto, cancellationToken);

        if (updatedProfile == null)
            return NotFound(new { message = "Profile not found" });

        return Ok(ToDto(updatedProfile));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // POST /api/profile/avatar  (multipart form, field "file")
    // ─────────────────────────────────────────────────────────────────────────

    [HttpPost("avatar")]
    // Rejects oversized uploads before the body is buffered; the 2 MB check in AvatarImage runs after.
    [RequestSizeLimit(AvatarImage.MaxBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = AvatarImage.MaxBytes + 64 * 1024)]
    public async Task<IActionResult> UploadAvatar(IFormFile? file, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        if (file == null || file.Length == 0)
            return BadRequest(new { message = AvatarImage.Message(AvatarImage.Rejection.Empty) });

        if (file.Length > AvatarImage.MaxBytes)
            return BadRequest(new { message = AvatarImage.Message(AvatarImage.Rejection.TooLarge) });

        byte[] data;
        using (var buffer = new MemoryStream((int)file.Length))
        {
            await file.CopyToAsync(buffer, cancellationToken);
            data = buffer.ToArray();
        }

        var (dataUrl, reason) = AvatarImage.ToDataUrl(data);
        if (dataUrl == null)
            return BadRequest(new { message = AvatarImage.Message(reason) });

        var profile = await _profileRepository.UpdateAvatarAsync(userId, dataUrl, cancellationToken);

        if (profile == null)
            return NotFound(new { message = "Profile not found" });

        return Ok(ToDto(profile));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // DELETE /api/profile/avatar  (back to initials)
    // ─────────────────────────────────────────────────────────────────────────

    [HttpDelete("avatar")]
    public async Task<IActionResult> RemoveAvatar(CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        var profile = await _profileRepository.UpdateAvatarAsync(userId, null, cancellationToken);

        if (profile == null)
            return NotFound(new { message = "Profile not found" });

        return Ok(ToDto(profile));
    }

    private static ProfileDto ToDto(Profile profile) => new()
    {
        FirstName = profile.FirstName,
        LastName = profile.LastName,
        Bio = profile.Bio,
        TelegramId = profile.TelegramId,
        Username = profile.User?.UserName,
        Email = profile.User?.Email,
        AvatarUrl = string.IsNullOrEmpty(profile.AvatarUrl) ? null : profile.AvatarUrl,
    };
}
