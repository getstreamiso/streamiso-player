using System.Diagnostics;
using System.Text.Json;

namespace StreamIso.Player;

/// <summary>
/// The graphics chip that may encode the video in the CPU's place (VA-API: Intel's), when the compose file hands
/// the container its device (/dev/dri). It counts as working only after encoding a few test pictures, with the
/// very options of the stream; a chip that then fails while a disc plays is left for the CPU, until the next disc
/// tries it again. What was found and what encodes now is told to the catalog in PLAYER_INFO/encoder.json.
/// </summary>
static class Gpu
{
    static readonly object gate = new();
    static string file = "";
    static string state = "off"; // "off": not looked for (the settings say the CPU), "none": no device, "failed", "ok"
    static string inUse = "";    // what the last encoder started runs on: "gpu", "cpu", or "" before the first
    static bool checking;

    /// <summary>The device ffmpeg opens, and whether the chip encodes only in its low-power mode.</summary>
    public static string Device { get; private set; } = "";
    public static bool LowPower { get; private set; }

    public static void Start(Settings settings)
    {
        lock (gate)
        {
            file = Path.Combine(settings.PlayerInfo, "encoder.json");
            Save(); // not what an earlier run left
        }

        Check(settings.Tuning);
    }

    /// <summary>Whether this encoder runs on the chip: the settings let it, and it works.</summary>
    public static bool Use(Tuning tuning)
    {
        lock (gate)
        {
            return tuning.Encoder != "cpu" && state == "ok";
        }
    }

    /// <summary>
    /// Tests the chip in the background, unless it is known to work or the settings do not want it. The CPU
    /// encodes meanwhile.
    /// </summary>
    public static void Check(Tuning tuning)
    {
        lock (gate)
        {
            if (checking || state == "ok" || tuning.Encoder == "cpu")
            {
                return;
            }

            checking = true;
        }

        Task.Run(() =>
        {
            var found = "failed";
            try
            {
                found = Probe(tuning);
            }
            catch (Exception e)
            {
                Log.Write("graphics chip: " + e.Message);
            }

            lock (gate)
            {
                checking = false;
                state = found;
                Save();
            }
        });
    }

    /// <summary>The chip stopped while encoding a disc.</summary>
    public static void Failed()
    {
        lock (gate)
        {
            state = "failed";
            Save();
        }

        Log.Write("graphics chip: failed while encoding, the CPU encodes instead");
    }

    /// <summary>An encoder started, on the chip or on the CPU.</summary>
    public static void Started(bool gpu)
    {
        lock (gate)
        {
            var now = gpu ? "gpu" : "cpu";
            if (inUse != now)
            {
                inUse = now;
                Save();
            }
        }
    }

    static string Probe(Tuning tuning)
    {
        var devices = Directory.Exists("/dev/dri") ? Directory.GetFiles("/dev/dri", "renderD*") : [];
        if (devices.Length == 0)
        {
            Log.Write("graphics chip: no /dev/dri in the container, the CPU encodes");
            return "none";
        }

        var why = "";
        foreach (var device in devices.Order())
        {
            foreach (var lowPower in new[] { false, true })
            {
                why = Test(tuning, device, lowPower);
                if (why == "")
                {
                    (Device, LowPower) = (device, lowPower);
                    Log.Write($"graphics chip: {device} encodes the video{(lowPower ? " (low-power mode)" : "")}");
                    return "ok";
                }
            }
        }

        Log.Write("graphics chip: cannot encode, the CPU does: " + why);
        return "failed";
    }

    // Encodes a few pictures as the stream does. The answer is ffmpeg's error, or "".
    static string Test(Tuning tuning, string device, bool lowPower)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-vaapi_device", device,
            "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=30,format=bgra", "-frames:v", "10",
            "-vf", VideoEncoder.GpuFilter(1280, 720) }
            .Concat(VideoEncoder.GpuOptions(tuning, lowPower)).Concat(["-b:v", "4000k", "-maxrate", "4000k", "-bufsize", "4000k", "-f", "null", "-"]))
        {
            start.ArgumentList.Add(arg);
        }

        using var ffmpeg = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        var error = ffmpeg.StandardError.ReadToEndAsync();
        if (!ffmpeg.WaitForExit(15000))
        {
            ffmpeg.Kill();
            return "no answer in 15 s";
        }

        return ffmpeg.ExitCode == 0 ? "" : error.Result.Split('\n').FirstOrDefault(l => l.Trim() != "") ?? "ffmpeg stopped";
    }

    static void Save()
    {
        try
        {
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<string, string> { ["gpu"] = state, ["in_use"] = inUse }));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"{file}: {e.Message}");
        }
    }
}
