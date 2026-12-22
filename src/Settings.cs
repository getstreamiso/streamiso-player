using System.Text.RegularExpressions;

namespace StreamIso.Player;

/// <summary>The player's settings, from the environment that docker-compose.yml passes (most from .env).</summary>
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

    public int Fps { get; init; } = 30;
    public int Bitrate { get; init; } = 4000;        // kbit/s, pictures up to 720 lines
    public int BlurayBitrate { get; init; } = 8000;  // kbit/s, taller pictures
    public int Threads { get; init; } = 4;
    public int KeyInterval { get; init; }            // frames; 0: one a second
    public string Profile { get; init; } = "baseline";

    /// <summary>The largest picture sent (STREAM_RESOLUTION; the catalog changes it for Blu-ray).</summary>
    public int ScreenWidth { get; init; } = 1024;
    public int ScreenHeight { get; init; } = 576;

    public string[] VlcOptions { get; init; } = [];

    public static Settings FromEnvironment()
    {
        static string Env(string name, string fallback = "") =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : fallback;
        static int Int(string name, int fallback) => int.TryParse(Env(name), out var n) && n > 0 ? n : fallback;

        var vlc = new List<string>
        {
            "--no-video-title-show", "--no-osd", "--no-snapshot-preview", "--no-stats", "--no-xlib",
            // Decoded pictures go to memory: a GPU surface (VA-API, VDPAU) cannot be converted for it.
            "--avcodec-hw=none",
        };

        // DVD_DEINTERLACE: VLC's deinterlace mode, or "off". "Automatic" (-1) leaves progressive discs alone.
        var deinterlace = Env("DVD_DEINTERLACE", "yadif");
        switch (deinterlace)
        {
            case "off" or "0" or "none":
                vlc.Add("--deinterlace=0");
                break;
            case "discard" or "blend" or "mean" or "bob" or "linear" or "x" or "yadif" or "yadif2x" or "phosphor" or "ivtc":
                vlc.Add("--deinterlace=-1");
                vlc.Add("--deinterlace-mode=" + deinterlace);
                break;
            default:
                Log.Write($"unknown DVD_DEINTERLACE '{deinterlace}', using yadif");
                vlc.Add("--deinterlace=-1");
                vlc.Add("--deinterlace-mode=yadif");
                break;
        }

        // Languages, as a DVD player's settings: two or three letters (pt, es...). Empty: the disc decides.
        foreach (var (name, option) in new[]
        {
            ("DVD_MENU_LANGUAGE", "menu-language"), ("DVD_AUDIO_LANGUAGE", "audio-language"),
            ("DVD_SUBTITLE_LANGUAGE", "sub-language"),
        })
        {
            var value = Env(name);
            if (value == "")
            {
                continue;
            }

            if (Regex.IsMatch(value, "^[A-Za-z]{2,3}$"))
            {
                vlc.Add($"--{option}={value}");
            }
            else
            {
                Log.Write($"ignoring {name} '{value}': use a two-letter code such as pt");
            }
        }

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

        var profile = Env("STREAM_H264_PROFILE", "baseline");
        if (profile is "constrained-baseline" or "constrained_baseline")
        {
            profile = "baseline"; // x264's baseline is what WebRTC calls constrained baseline
        }

        return new Settings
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
            Fps = Int("STREAM_FPS", 30),
            Bitrate = Int("STREAM_BITRATE", 4000),
            BlurayBitrate = Int("BLURAY_BITRATE", 8000),
            Threads = Int("ENCODER_THREADS", 4),
            KeyInterval = Int("STREAM_KEYINT", 0),
            Profile = profile,
            ScreenWidth = width,
            ScreenHeight = height,
            VlcOptions = vlc.ToArray(),
        };
    }
}

static class Log
{
    public static void Write(string message) => Console.WriteLine($"[player] {message}");
}
