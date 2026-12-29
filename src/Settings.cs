namespace StreamIso.Player;

/// <summary>
/// The player's settings, from the environment that docker-compose.yml passes. The ones the catalog's settings
/// screen changes are in <see cref="Tuning"/>, read again each time a disc opens.
/// </summary>
sealed record Settings
{
    /// <summary>The catalog's folder: settings.json, and a folder per session with its current and command files.</summary>
    public string StateDir { get; init; } = "/state";
    public string MediaPrefix { get; init; } = "/media/";
    public string PlayerInfo { get; init; } = "/info";
    public string HlsDir { get; init; } = "/hls";
    public string WebRoot { get; init; } = "/app/www";

    /// <summary>The session these settings are of ("1", "2"...), "" for the player's own.</summary>
    public string Session { get; init; } = "";

    /// <summary>The first session's rc port; the next ones follow it (4212, 4213...).</summary>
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

    /// <summary>The catalog's settings file, the same for every session.</summary>
    public string TuningFile => Path.Combine(StateDir, "settings.json");

    /// <summary>What to open in this session, and the commands for it (see <see cref="Launcher"/>).</summary>
    public string StateFile => Path.Combine(StateDir, Session, "current");
    public string CommandFile => Path.Combine(StateDir, Session, "command");

    /// <summary>
    /// The settings of session n: its own rc port, and its own folders for HLS (HLS_DIR/n) and for what it tells
    /// the catalog (PLAYER_INFO/n).
    /// </summary>
    public Settings ForSession(int n) => this with
    {
        Session = n.ToString(),
        RcPort = RcPort + n - 1,
        HlsDir = Path.Combine(HlsDir, n.ToString()),
        PlayerInfo = Path.Combine(PlayerInfo, n.ToString()),
    };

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
            StateDir = Env("STATE_DIR", "/state"),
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
    // ViewerTokens tells the catalog that this player takes its tokens (see ViewerTokens).
    sealed record Saved(string Viewer, string Admin, bool ViewerTokens = false);

    public static (string Viewer, string Admin) Load(string file)
    {
        try
        {
            if (File.Exists(file) && System.Text.Json.JsonSerializer.Deserialize<Saved>(File.ReadAllText(file), Options) is
                { Viewer.Length: >= 16, Admin.Length: >= 16 } s)
            {
                if (!s.ViewerTokens)
                {
                    Write(file, s with { ViewerTokens = true }); // made by an older player
                }
                else if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(file, Owner);
                }

                return (s.Viewer, s.Admin);
            }
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            Log.Write($"{file}: {e.Message}; new passwords are made");
        }

        var made = new Saved(Random(), Random(), true);
        Write(file, made);
        return (made.Viewer, made.Admin);
    }

    const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite; // of nobody else on the machine

    static void Write(string file, Saved saved)
    {
        var tmp = file + ".tmp";
        File.Delete(tmp);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = Owner;
        }

        using (var stream = new FileStream(tmp, options))
        {
            System.Text.Json.JsonSerializer.Serialize(stream, saved, Options);
        }

        File.Move(tmp, file, overwrite: true);
    }

    static readonly System.Text.Json.JsonSerializerOptions Options = new() { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower };

    static string Random() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

static class Log
{
    public static void Write(string message) => Console.WriteLine($"[player] {message}");
}
