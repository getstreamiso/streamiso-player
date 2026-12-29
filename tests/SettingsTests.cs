namespace StreamIso.Player.Tests;

public class SettingsTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("player-tests").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void SecretsAreMadeOnceAndOnlyTheOwnerReadsThem()
    {
        var file = Path.Combine(folder, "secrets.json");
        var first = Secrets.Load(file);
        Assert.Equal(first, Secrets.Load(file));
        Assert.Contains("\"viewer_tokens\":true", File.ReadAllText(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public void SecretsOfAnOlderPlayerStay()
    {
        var file = Path.Combine(folder, "secrets.json");
        File.WriteAllText(file, """{"viewer":"0123456789abcdef","admin":"fedcba9876543210"}""");
        Assert.Equal(("0123456789abcdef", "fedcba9876543210"), Secrets.Load(file));
        Assert.Contains("\"viewer_tokens\":true", File.ReadAllText(file));
        Assert.Equal(("0123456789abcdef", "fedcba9876543210"), Secrets.Load(file));
    }

    [Fact]
    public void TuningKeepsTheDefaultOfAWrongValue()
    {
        var file = Path.Combine(folder, "settings.json");
        File.WriteAllText(file, """{"bitrate":"x","profile":"high","sessions":99,"menu_language":"pt;rm","viewer_tokens":true}""");
        var t = Tuning.Read(file, new Tuning());
        Assert.Equal(4000, t.Bitrate);
        Assert.Equal("high", t.Profile);
        Assert.Equal(Tuning.MaxSessions, t.Sessions);
        Assert.Equal("", t.MenuLanguage);
        Assert.True(t.ViewerTokens);
    }

    [Fact]
    public void AnOlderCatalogStillUsesThePassword()
    {
        var file = Path.Combine(folder, "settings.json");
        File.WriteAllText(file, """{"bitrate":3000}""");
        Assert.False(Tuning.Read(file, new Tuning()).ViewerTokens);
        Assert.False(Tuning.Read(Path.Combine(folder, "none"), new Tuning()).ViewerTokens);
    }
}
