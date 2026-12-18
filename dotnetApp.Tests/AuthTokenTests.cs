namespace dotnetApp.Tests;

/// <summary>Refresh tokens are stored as hashes; the refresh endpoint relies on the formats below.</summary>
public class AuthTokenTests
{
    // GenerateRefreshToken only uses RandomNumberGenerator, so its other dependencies can be null.
    private static readonly TokenService Tokens = new(null!, null!, null!);

    [Fact]
    public void Raw_refresh_tokens_are_88_characters()
    {
        // AuthController.RawRefreshTokenLength: the legacy plaintext lookup only accepts this length.
        Assert.Equal(88, Tokens.GenerateRefreshToken().Length);
    }

    [Fact]
    public void Refresh_tokens_are_unique()
    {
        Assert.NotEqual(Tokens.GenerateRefreshToken(), Tokens.GenerateRefreshToken());
    }

    [Fact]
    public void The_stored_hash_is_stable_and_not_the_token()
    {
        var token = Tokens.GenerateRefreshToken();
        var hash = TokenService.HashRefreshToken(token);

        Assert.Equal(hash, TokenService.HashRefreshToken(token));
        Assert.NotEqual(token, hash);
        // 44 characters, so a hash copied from the database can never pass as an 88-character raw token.
        Assert.Equal(44, hash.Length);
    }
}
