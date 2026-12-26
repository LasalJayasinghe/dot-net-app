public class RegisterDto
{
    public required string FullName { get; set; }
    public required string Email { get; set; }
    public required string Password { get; set; }
}

public class ProfileDto
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Bio { get; set; }
    public string? Email { get; set; }
    public string? Username { get; set; }
    public string? TelegramId { get; set; }

    /// <summary>
    /// The profile picture as a data URL, or null when none is set. Read-only: PUT /api/profile
    /// ignores it; use POST and DELETE /api/profile/avatar to change it.
    /// </summary>
    public string? AvatarUrl { get; set; }
}

public class UpdateTelegramIdDto
{
    public required string TelegramId { get; set; }
}

public class ChangePasswordDto
{
    public required string CurrentPassword { get; set; }
    public required string NewPassword { get; set; }
}