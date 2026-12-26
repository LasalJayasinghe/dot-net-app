/// <summary>
/// Checks an uploaded profile picture and turns it into the data URL kept in Profile.AvatarUrl.
/// The type is decided from the file's first bytes, not its name or the browser's header, so only
/// real JPEG, PNG and WebP images are stored. SVG is never accepted because it can carry script.
/// </summary>
public static class AvatarImage
{
    public const long MaxBytes = 2 * 1024 * 1024;

    public enum Rejection
    {
        None,
        Empty,
        TooLarge,
        UnsupportedType,
    }

    public static string? DetectContentType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";

        if (data.Length >= 8
            && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return "image/png";

        if (data.Length >= 12
            && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
            return "image/webp";

        return null;
    }

    /// <summary>Returns the data URL to store, or null with the reason it was refused.</summary>
    public static (string? DataUrl, Rejection Reason) ToDataUrl(byte[] data)
    {
        if (data.Length == 0) return (null, Rejection.Empty);
        if (data.Length > MaxBytes) return (null, Rejection.TooLarge);

        var contentType = DetectContentType(data);
        if (contentType == null) return (null, Rejection.UnsupportedType);

        return ($"data:{contentType};base64,{Convert.ToBase64String(data)}", Rejection.None);
    }

    public static string Message(Rejection reason) => reason switch
    {
        Rejection.Empty => "No picture was uploaded.",
        Rejection.TooLarge => "The picture is larger than 2 MB.",
        Rejection.UnsupportedType => "Only JPG, PNG or WebP pictures are allowed.",
        _ => string.Empty,
    };
}
