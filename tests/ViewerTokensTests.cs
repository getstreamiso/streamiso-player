namespace StreamIso.Player.Tests;

public class ViewerTokensTests
{
    const string Key = "0123456789abcdef0123456789abcdef";
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    static string Token(string session, long lapses, string key = Key) => $"v1.{session}.{lapses}.{ViewerTokens.Sign(session, lapses, key)}";

    [Fact]
    public void OpensItsOwnSessionUntilItLapses()
    {
        var token = Token("2", 1_800_000_060);
        Assert.True(ViewerTokens.Valid(token, "2", Key, Now));
        Assert.False(ViewerTokens.Valid(token, "1", Key, Now));
        Assert.False(ViewerTokens.Valid(token, "2", Key, Now.AddSeconds(60)));
    }

    // The catalog makes the same one: its test (TestStreamToken) has this very token.
    [Fact]
    public void IsTheCatalogs() =>
        Assert.Equal("v1.1.1800000060.PhvK-tZBzZeh7VqjrayZoi7MPimIYaSWZM9yRI-pOqU", Token("1", 1_800_000_060));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1.")]
    [InlineData("v1.1.1800000060.")]
    [InlineData("v1.1.-1.x")]
    [InlineData("v1.1.99999999999999999999.x")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void RefusesAnythingElse(string? token) => Assert.False(ViewerTokens.Valid(token, "1", Key, Now));

    [Fact]
    public void RefusesAnotherKeyOrNone()
    {
        Assert.False(ViewerTokens.Valid(Token("1", 1_800_000_060, "another"), "1", Key, Now));
        Assert.False(ViewerTokens.Valid(Token("1", 1_800_000_060, ""), "1", "", Now));
    }

    [Fact]
    public void RefusesAChangedToken()
    {
        var token = Token("1", 1_800_000_060);
        Assert.False(ViewerTokens.Valid(token.Replace(".1800000060.", ".1900000060."), "1", Key, Now));
    }
}
