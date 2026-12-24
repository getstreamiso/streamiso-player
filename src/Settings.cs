namespace StreamIso.Player;

/// <summary>
/// The player's settings, from the environment that docker-compose.yml passes. The ones the catalog's settings
/// screen changes are in <see cref="Tuning"/>, read again each time a disc opens.
/// </summary>
sealed record Settings
{
    public string StateFile { get; init; } = "/state/current";
    public string MediaPrefix { get; init; } = "/media/";
    public string PlayerInfo { get; init; } = "/info";
    public string HlsDir { get; init; } = "/hls";
    public string WebRoot { get; init; } = "/app/www";

    public int RcPort { get; init; } = 4212;
    public int HttpPort { get; init; } = 8080;
    public int RtcPortFirst { get; init; } = 52000;
    public int RtcPortLast { get; init; } = 52100;

    /// <summary>Addresses the browsers reach the server at (SERVER_IP, comma-separated).</summary>
    public string[] ServerIps { get; init; } = [];

    /// <summary>The passwords the catalog uses: of the stream page, and of the admin calls (see <see cref="Secrets"/>).</summary>
    public string ViewerPassword { get; init; } = "";
    public string AdminPassword { get; init; } = "";

    /// <summary>The largest picture sent at the start; the catalog sets it for each disc.</summary>
    public int ScreenWidth { get; init; } = 1024;
    public int ScreenHeight { get; init; } = 576;

    /// <summary>libVLC's options that never change; <see cref="Tuning.VlcOptions"/> adds the others.</summary>
    public string[] BaseVlcOptions { get; init; } = [];

    /// <summary>The catalog's settings file, next to the state file.</summary>
    public string TuningFile => Path.Combine(Path.GetDirectoryName(StateFile) ?? ".", "settings.json");

    Tuning tuning = new();

    /// <summary>The settings screen's values in use: replaced when a disc opens with other ones in the file.</summary>
    public Tuning Tuning
    {
        get => Volatile.Read(ref tuning);
        set => Volatile.Write(ref tuning, value);
    }

    public string[] VlcOptions() => [.. BaseVlcOptions, .. Tuning.VlcOptions()];

    public static Settings FromEnvironment()
    {
        static string Env(string name, string fallback = "") =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : fallback;
        static int Int(string name, int fallback) => int.TryParse(Env(name), out var n) && n > 0 ? n : fallback;

        var (first, last) = (52000, 52100);
        var ports = Env("RTC_PORTS", "52000-52100").Split('-');
        if (ports.Length == 2 && int.TryParse(ports[0], out var a) && int.TryParse(ports[1], out var b) && a > 0 && b >= a)
        {
            (first, last) = (a, b);
        }

        var info = Env("PLAYER_INFO", "/info");
        var (viewer, admin) = Secrets.Load(Path.Combine(info, "secrets.json"));
        var settings = new Settings
        {
            StateFile = Env("STATE_FILE", "/state/current"),
            MediaPrefix = Env("MEDIA_PREFIX", "/media/"),
            PlayerInfo = info,
            HlsDir = Env("HLS_DIR", "/hls"),
            WebRoot = Env("WEB_ROOT", Path.Combine(AppContext.BaseDirectory, "www")),
            RcPort = Int("RC_PORT", 4212),
            HttpPort = Int("HTTP_PORT", 8080),
            RtcPortFirst = first,
            RtcPortLast = last,
            ServerIps = Env("SERVER_IP").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ViewerPassword = viewer,
            AdminPassword = admin,
            BaseVlcOptions =
            [
                "--no-video-title-show", "--no-osd", "--no-snapshot-preview", "--no-stats", "--no-xlib",
                // Decoded pictures go to memory: a GPU surface (VA-API, VDPAU) cannot be converted for it.
                "--avcodec-hw=none",
            ],
        };
        settings.Tuning = Tuning.Read(settings.TuningFile, new Tuning());
        return settings;
    }
}

/// <summary>
/// The passwords between the catalog and the player, made at random the first time and kept in the player-info
/// volume, which the catalog reads: there is nothing to set.
/// </summary>
static class Secrets
{
    sealed record Saved(string Viewer, string Admin);

    public static (string Viewer, string Admin) Load(string file)
    {
        try
        {
            if (File.Exists(file) && System.Text.Json.JsonSerializer.Deserialize<Saved>(File.ReadAllText(file), Options) is
                { Viewer.Length: >= 16, Admin.Length: >= 16 } s)
            {
                return (s.Viewer, s.Admin);
            }
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            Log.Write($"{file}: {e.Message}; new passwords are made");
        }

        var made = new Saved(Random(), Random());
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(made, Options));
        File.Move(tmp, file, overwrite: true);
        return (made.Viewer, made.Admin);
    }

    static readonly System.Text.Json.JsonSerializerOptions Options = new() { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower };

    static string Random() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

static class Log
{
    public static void Write(string message) => Console.WriteLine($"[player] {message}");
}
