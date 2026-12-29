using System.Collections.Concurrent;
using System.Diagnostics;

namespace StreamIso.Player;

/// <summary>
/// Encodes pictures to H.264 with ffmpeg (on the graphics chip, or x264 with zero-latency settings) and hands out one
/// access unit (one encoded picture, Annex B) at a time. The stored picture (720x480 or 720x576) is scaled to
/// square pixels at its display aspect, so the browser shows it with the right shape.
/// </summary>
sealed class VideoEncoder : IDisposable
{
    readonly Process ffmpeg;
    readonly Thread reader;

    // When each picture written was shown: the encoder gives one out for each one in, in order.
    readonly ConcurrentQueue<TimeSpan> times = new();

    /// <summary>Called with each encoded picture, when it was shown and when the next one was.</summary>
    public event Action<byte[], TimeSpan, TimeSpan>? AccessUnit;

    public VideoEncoder(Tuning tuning, int width, int height, int outWidth, int outHeight, int rate, bool gpu)
    {
        Width = width;
        Height = height;
        OutWidth = outWidth;
        OutHeight = outHeight;
        Tuning = tuning;
        Rate = rate;
        Gpu = gpu;
        var fps = rate.ToString();
        var bitrate = (outHeight > 720 ? tuning.BlurayBitrate : tuning.Bitrate) + "k";
        var keyint = (tuning.KeyInterval > 0 ? tuning.KeyInterval : rate).ToString();

        var start = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };

        foreach (var arg in (string[])
        [
            "-hide_banner", "-loglevel", "error", .. gpu ? new[] { "-vaapi_device", StreamIso.Player.Gpu.Device } : [],
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{width}x{height}", "-r", fps, "-i", "pipe:0",
            "-vf", gpu ? GpuFilter(outWidth, outHeight) : $"scale={outWidth}:{outHeight}:flags=bicubic,setsar=1,format=yuv420p",
            .. gpu ? GpuOptions(tuning, StreamIso.Player.Gpu.LowPower) : CpuOptions(tuning),
            // A keyframe every second with its SPS/PPS, so a viewer who joins late starts within a second.
            "-g", keyint,
            "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", bitrate,
            "-f", "h264", "pipe:1",
        ])
        {
            start.ArgumentList.Add(arg);
        }

        ffmpeg = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        reader = new Thread(ReadAccessUnits) { IsBackground = true, Name = "h264-reader" };
        reader.Start();
        Console.WriteLine($"encoder: {width}x{height} -> {outWidth}x{outHeight} H.264 {bitrate} at {fps} fps on the {(gpu ? "graphics chip" : "CPU")}");
        StreamIso.Player.Gpu.Started(gpu);
    }

    // AUD NAL units mark where each picture starts (see ReadAccessUnits). x264's "baseline" is what WebRTC calls
    // constrained baseline (42e0xx), which every browser decodes.
    static string[] CpuOptions(Tuning tuning) =>
    [
        "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency", "-profile:v", tuning.Profile,
        "-threads", tuning.Threads.ToString(), "-x264-params", "repeat-headers=1:aud=1:scenecut=0",
    ];

    /// <summary>The picture goes to the chip as it is: the chip scales it and converts its colors.</summary>
    public static string GpuFilter(int outWidth, int outHeight) =>
        $"hwupload,scale_vaapi={outWidth}:{outHeight}:format=nv12:out_color_matrix=smpte170m:out_range=tv,setsar=1";

    /// <summary>One picture in, one out: no B-frames and no queue, each keyframe with its SPS/PPS.</summary>
    public static string[] GpuOptions(Tuning tuning, bool lowPower) =>
    [
        "-c:v", "h264_vaapi", "-low_power", lowPower ? "1" : "0",
        "-profile:v", tuning.Profile == "baseline" ? "constrained_baseline" : tuning.Profile,
        "-bf", "0", "-async_depth", "1", "-idr_interval", "0", "-aud", "1",
    ];

    public int Width { get; }

    public int Height { get; }

    public int OutWidth { get; }

    public int OutHeight { get; }

    /// <summary>The settings it encodes with: another disc may bring other ones.</summary>
    public Tuning Tuning { get; }

    /// <summary>The pictures a second it shares the bit rate among; they may come at any pace.</summary>
    public int Rate { get; }

    /// <summary>Whether the graphics chip encodes, not the CPU.</summary>
    public bool Gpu { get; }

    /// <summary>ffmpeg stopped by itself: nothing more comes from this encoder.</summary>
    public bool Stopped => ffmpeg.HasExited;

    /// <summary>at: when the picture was shown.</summary>
    public bool Write(byte[] bgra, TimeSpan at)
    {
        if (bgra.Length != Width * Height * 4 || ffmpeg.HasExited)
        {
            return false;
        }

        times.Enqueue(at); // before the picture: the reader looks for it as soon as ffmpeg answers
        try
        {
            ffmpeg.StandardInput.BaseStream.Write(bgra);
            ffmpeg.StandardInput.BaseStream.Flush();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // Splits the Annex B byte stream at access unit delimiters (NAL type 9). Each unit is passed on, without
    // its delimiter, as soon as the next one starts.
    void ReadAccessUnits()
    {
        var stream = ffmpeg.StandardOutput.BaseStream;
        var pending = new List<byte>(256 * 1024);
        var chunk = new byte[64 * 1024];
        var scanFrom = 0;
        var unitStart = -1;
        int read;
        try
        {
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                pending.AddRange(chunk.AsSpan(0, read));
                var data = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending);
                for (var i = scanFrom; i + 3 < data.Length; i++)
                {
                    if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1 || (data[i + 3] & 0x1F) != 9)
                    {
                        continue;
                    }

                    var codeStart = i > 0 && data[i - 1] == 0 ? i - 1 : i; // 4-byte start code
                    if (unitStart >= 0)
                    {
                        times.TryDequeue(out var at);
                        var next = times.TryPeek(out var after) ? after : at;
                        AccessUnit?.Invoke(SkipDelimiter(data[unitStart..codeStart].ToArray()), at, next);
                    }

                    unitStart = codeStart;
                    i += 3;
                }

                if (unitStart > 0)
                {
                    pending.RemoveRange(0, unitStart);
                    unitStart = 0;
                }

                scanFrom = Math.Max(unitStart + 4, pending.Count - 3);
            }
        }
        catch (IOException)
        {
        }

        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            Console.WriteLine($"encoder: ffmpeg stopped (exit code {(ffmpeg.WaitForExit(1000) ? ffmpeg.ExitCode : -1)})");
        }
        catch (InvalidOperationException)
        {
            // disposed: replaced by a new encoder
        }
    }

    // The unit begins with its AUD (start code + 2 bytes); the packetizer does not need it.
    static byte[] SkipDelimiter(byte[] unit)
    {
        var next = (unit[2] == 1 ? 3 : 4) + 2;
        return next < unit.Length ? unit[next..] : unit;
    }

    public void Dispose()
    {
        try
        {
            ffmpeg.StandardInput.Close();
            if (!ffmpeg.WaitForExit(2000))
            {
                ffmpeg.Kill();
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (IOException)
        {
        }

        ffmpeg.Dispose();
    }
}
