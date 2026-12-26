namespace dotnetApp.Tests;

/// <summary>POST /api/profile/avatar stores only what AvatarImage accepts.</summary>
public class AvatarImageTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static readonly byte[] Webp = "RIFF\0\0\0\0WEBPVP8 "u8.ToArray();

    [Fact]
    public void Jpeg_png_and_webp_are_recognised_from_their_bytes()
    {
        Assert.Equal("image/jpeg", AvatarImage.DetectContentType(Jpeg));
        Assert.Equal("image/png", AvatarImage.DetectContentType(Png));
        Assert.Equal("image/webp", AvatarImage.DetectContentType(Webp));
    }

    [Fact]
    public void Accepted_pictures_become_a_data_url_of_the_same_bytes()
    {
        var (dataUrl, reason) = AvatarImage.ToDataUrl(Png);

        Assert.Equal(AvatarImage.Rejection.None, reason);
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), dataUrl);
    }

    [Fact]
    public void Svg_and_other_files_are_refused()
    {
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray();
        var gif = "GIF89a\u0001\0\u0001\0"u8.ToArray();

        Assert.Equal(AvatarImage.Rejection.UnsupportedType, AvatarImage.ToDataUrl(svg).Reason);
        Assert.Equal(AvatarImage.Rejection.UnsupportedType, AvatarImage.ToDataUrl(gif).Reason);
        Assert.Null(AvatarImage.ToDataUrl(svg).DataUrl);
    }

    [Fact]
    public void Empty_and_oversized_files_are_refused()
    {
        Assert.Equal(AvatarImage.Rejection.Empty, AvatarImage.ToDataUrl([]).Reason);

        var tooBig = new byte[AvatarImage.MaxBytes + 1];
        Jpeg.CopyTo(tooBig, 0);
        Assert.Equal(AvatarImage.Rejection.TooLarge, AvatarImage.ToDataUrl(tooBig).Reason);
    }

    [Fact]
    public void A_picture_of_exactly_two_megabytes_is_allowed()
    {
        var atLimit = new byte[AvatarImage.MaxBytes];
        Jpeg.CopyTo(atLimit, 0);
        Assert.Equal(AvatarImage.Rejection.None, AvatarImage.ToDataUrl(atLimit).Reason);
    }
}
