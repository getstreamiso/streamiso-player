using System.Text.Json;
using System.Text.RegularExpressions;

namespace StreamIso.Player;

/// <summary>
/// The settings the catalog's settings screen changes: video quality and the DVD options. The catalog writes them
/// to state/settings.json, and the player reads that file each time it opens a disc; until there is one, the
/// defaults below hold.
/// </summary>
sealed record Tuning
{
    static readonly string[] Profiles = ["baseline", "main", "high"];
    static readonly string[] Encoders = ["auto", "gpu", "cpu"];
    static readonly string[] DeinterlaceModes =
        ["discard", "blend", "mean", "bob", "linear", "x", "yadif", "yadif2x", "phosphor", "ivtc", "off"];

    public int Fps { get; init; }                    // the most pictures a second; 0: as many as the disc has
    public int Bitrate { get; init; } = 4000;        // kbit/s, pictures up to 720 lines
    public int BlurayBitrate { get; init; } = 8000;  // kbit/s, taller pictures
    public string Encoder { get; init; } = "auto";   // auto and gpu: the graphics chip when it works (see Gpu.cs)
    public int Threads { get; init; } = 4;
    public int KeyInterval { get; init; }            // frames; 0: one a second
    public string Profile { get; init; } = "baseline";
    public string Deinterlace { get; init; } = "yadif";
    public string MenuLanguage { get; init; } = "";
    public string AudioLanguage { get; init; } = "";
    public string SubtitleLanguage { get; init; } = "";
    public int Sessions { get; init; } = 2;          // discs at once (see Program.cs), at most MaxSessions

    /// <summary>
    /// The catalog gives each viewer a token (see <see cref="ViewerTokens"/>): the viewer password opens nothing then.
    /// An older catalog does not say so, and still sends the password.
    /// </summary>
    public bool ViewerTokens { get; init; }

    public const int MaxSessions = 8;

    /// <summary>The most pictures a second sent: no disc has more than 60.</summary>
    public int MostFps => Fps > 0 ? Fps : 60;

    /// <summary>libVLC's options for these settings; libVLC takes them when it starts (see Vlc.Rebuild).</summary>
    public string[] VlcOptions()
    {
        var vlc = new List<string>();
        // "Automatic" (-1) leaves progressive discs alone.
        if (Deinterlace == "off")
        {
            vlc.Add("--deinterlace=0");
        }
        else
        {
            vlc.Add("--deinterlace=-1");
            vlc.Add("--deinterlace-mode=" + Deinterlace);
        }

        // Languages, as a DVD player's settings: two or three letters (pt, es...). Empty: the disc decides.
        foreach (var (value, option) in new[]
        {
            (MenuLanguage, "menu-language"), (AudioLanguage, "audio-language"), (SubtitleLanguage, "sub-language"),
        })
        {
            if (value != "")
            {
                vlc.Add($"--{option}={value}");
            }
        }

        return vlc.ToArray();
    }

    /// <summary>The settings in the catalog's file at path; a value missing or not valid there keeps fallback's.</summary>
    public static Tuning Read(string path, Tuning fallback)
    {
        Dictionary<string, JsonElement>? values;
        try
        {
            values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path));
        }
        catch (FileNotFoundException)
        {
            return fallback;
        }
        catch (DirectoryNotFoundException)
        {
            return fallback;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write($"{path}: {e.Message}");
            return fallback;
        }

        if (values is null)
        {
            return fallback;
        }

        return Checked(fallback, (name, fallbackText) => values.TryGetValue(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                _ => fallbackText,
            }
            : fallbackText) with
        {
            ViewerTokens = values.TryGetValue("viewer_tokens", out var tokens) && tokens.ValueKind == JsonValueKind.True,
        };
    }

    // Builds the settings from text values (get: name and the current value as text), keeping the current value
    // of any that is not valid. An empty text also keeps it, but an empty language means "the disc decides".
    static Tuning Checked(Tuning t, Func<string, string, string> get)
    {
        int Int(string name, int current, int min)
        {
            var text = get(name, current.ToString());
            if (text == "")
            {
                return current;
            }

            if (int.TryParse(text, out var n) && n >= min)
            {
                return n;
            }

            Log.Write($"ignoring {name} '{text}'");
            return current;
        }

        string Choice(string name, string current, string[] choices)
        {
            var text = get(name, current).ToLowerInvariant();
            text = text switch
            {
                "constrained-baseline" or "constrained_baseline" => "baseline",
                "none" or "0" => "off",
                _ => text,
            };
            if (text == "" || choices.Contains(text))
            {
                return text == "" ? current : text;
            }

            Log.Write($"ignoring {name} '{text}'");
            return current;
        }

        string Language(string name, string current)
        {
            var text = get(name, current).ToLowerInvariant();
            if (text == "" || Regex.IsMatch(text, "^[a-z]{2,3}$"))
            {
                return text;
            }

            Log.Write($"ignoring {name} '{text}': use a two-letter code such as pt");
            return current;
        }

        return new Tuning
        {
            Fps = Int("fps", t.Fps, 0),
            Bitrate = Int("bitrate", t.Bitrate, 1),
            BlurayBitrate = Int("bluray_bitrate", t.BlurayBitrate, 1),
            Encoder = Choice("encoder", t.Encoder, Encoders),
            Threads = Int("threads", t.Threads, 1),
            KeyInterval = Int("keyint", t.KeyInterval, 0),
            Profile = Choice("profile", t.Profile, Profiles),
            Deinterlace = Choice("deinterlace", t.Deinterlace, DeinterlaceModes),
            MenuLanguage = Language("menu_language", t.MenuLanguage),
            AudioLanguage = Language("audio_language", t.AudioLanguage),
            SubtitleLanguage = Language("subtitle_language", t.SubtitleLanguage),
            Sessions = Math.Min(Int("sessions", t.Sessions, 1), MaxSessions),
        };
    }
}
