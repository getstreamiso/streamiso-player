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

    public string ViewerPassword { get; init; } = "neko";
    public string AdminPassword { get; init; } = "";

    /// <summary>The largest picture sent at the start (STREAM_RESOLUTION); the catalog sets it for each disc.</summary>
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

        var (width, height) = (1024, 576);
        var size = Env("STREAM_RESOLUTION", "1024x576").ToLowerInvariant().Split('x');
        if (size.Length == 2 && int.TryParse(size[0], out var w) && int.TryParse(size[1], out var h) && w > 0 && h > 0)
        {
            (width, height) = (w, h);
        }

        var settings = new Settings
        {
            StateFile = Env("STATE_FILE", "/state/current"),
            MediaPrefix = Env("MEDIA_PREFIX", "/media/"),
            PlayerInfo = Env("PLAYER_INFO", "/info"),
            HlsDir = Env("HLS_DIR", "/hls"),
            WebRoot = Env("WEB_ROOT", Path.Combine(AppContext.BaseDirectory, "www")),
            RcPort = Int("RC_PORT", 4212),
            HttpPort = Int("HTTP_PORT", 8080),
            RtcPortFirst = first,
            RtcPortLast = last,
            ServerIps = Env("SERVER_IP").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ViewerPassword = Env("NEKO_PASSWORD", "neko"),
            AdminPassword = Env("NEKO_ADMIN_PASSWORD"),
            ScreenWidth = width,
            ScreenHeight = height,
            BaseVlcOptions =
            [
                "--no-video-title-show", "--no-osd", "--no-snapshot-preview", "--no-stats", "--no-xlib",
                // Decoded pictures go to memory: a GPU surface (VA-API, VDPAU) cannot be converted for it.
                "--avcodec-hw=none",
            ],
        };
        settings.Tuning = Tuning.Read(settings.TuningFile, Tuning.FromEnvironment());
        return settings;
    }
}

static class Log
{
    public static void Write(string message) => Console.WriteLine($"[player] {message}");
}
