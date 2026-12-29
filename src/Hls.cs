using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StreamIso.Player;

/// <summary>
/// HLS for TVs whose WebRTC cannot connect (webOS 3): the H.264 the viewers get, untouched, plus the sound in
/// AAC, cut into one-second segments in HLS_DIR (index.m3u8, seg00000.ts...), which the catalog serves. It runs
/// only between the catalog's broadcast start and stop (see Web).
/// </summary>
sealed class Hls
{
    readonly Settings settings;
    readonly object gate = new();
    Process? ffmpeg;
    BlockingCollection<byte[]>? videoQueue;
    BlockingCollection<short[]>? audioQueue;

    public Hls(Settings settings)
    {
        this.settings = settings;
        // There from the start: the catalog offers the plain video once it sees the folder.
        Directory.CreateDirectory(settings.HlsDir);
    }

    public bool Active
    {
        get
        {
            lock (gate)
            {
                return ffmpeg is { HasExited: false };
            }
        }
    }

    /// <summary>False if it was running already.</summary>
    public bool Start()
    {
        lock (gate)
        {
            if (ffmpeg is { HasExited: false })
            {
                return false;
            }

            Directory.CreateDirectory(settings.HlsDir);
            var fifo = Path.Combine(Path.GetTempPath(), $"hls-audio-{settings.Session}.pcm");
            File.Delete(fifo);
            if (mkfifo(fifo, 0x180) != 0) // 0600
            {
                throw new IOException("mkfifo failed: " + Marshal.GetLastPInvokeError());
            }

            var start = new ProcessStartInfo("ffmpeg") { RedirectStandardInput = true, UseShellExecute = false };
            foreach (var arg in new[]
            {
                "-hide_banner", "-loglevel", Environment.GetEnvironmentVariable("HLS_LOG") ?? "error",
                // Little probing: the catalog waits for two segments, and the stream holds no surprises.
                "-fflags", "nobuffer", "-probesize", "32768", "-analyzeduration", "0", "-use_wallclock_as_timestamps", "1",
                "-f", "h264", "-framerate", settings.Tuning.MostFps.ToString(), "-i", "pipe:0",
                "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", fifo,
                "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "aac", "-b:a", "128k",
                "-f", "hls", "-hls_time", "1", "-hls_list_size", "4", "-hls_flags", "delete_segments+omit_endlist",
                "-hls_segment_filename", Path.Combine(settings.HlsDir, "seg%05d.ts"),
                Path.Combine(settings.HlsDir, "index.m3u8"),
            })
            {
                start.ArgumentList.Add(arg);
            }

            var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
            var video = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), settings.Tuning.MostFps * 4);
            var audio = new BlockingCollection<short[]>(new ConcurrentQueue<short[]>(), 200);
            ffmpeg = process;
            videoQueue = video;
            audioQueue = audio;

            new Thread(() =>
            {
                try
                {
                    var input = process.StandardInput.BaseStream;
                    foreach (var unit in video.GetConsumingEnumerable())
                    {
                        input.Write([0, 0, 0, 1, 9, 0xF0]); // the access unit delimiter the encoder's split took off
                        input.Write(unit);
                        input.Flush();
                    }
                }
                catch (IOException)
                {
                }
            }) { IsBackground = true, Name = "hls-video" }.Start();

            new Thread(() =>
            {
                try
                {
                    using var pipe = new FileStream(fifo, FileMode.Open, FileAccess.Write); // waits for ffmpeg to open it
                    foreach (var frame in audio.GetConsumingEnumerable())
                    {
                        pipe.Write(MemoryMarshal.AsBytes(frame.AsSpan()));
                    }
                }
                catch (IOException)
                {
                }
            }) { IsBackground = true, Name = "hls-audio" }.Start();

            Log.Write("HLS started");
            return true;
        }
    }

    /// <summary>False if it was not running.</summary>
    public bool Stop()
    {
        Process? process;
        lock (gate)
        {
            process = ffmpeg;
            ffmpeg = null;
            videoQueue?.CompleteAdding();
            audioQueue?.CompleteAdding();
            videoQueue = null;
            audioQueue = null;
        }

        if (process is null)
        {
            return false;
        }

        try
        {
            if (!process.WaitForExit(3000))
            {
                process.Kill();
            }
        }
        catch (InvalidOperationException)
        {
        }

        process.Dispose();
        Log.Write("HLS stopped");
        return true;
    }

    public void WriteVideo(byte[] unit) => videoQueue?.TryAdd(unit);

    public void WriteAudio(short[] frame) => audioQueue?.TryAdd(frame);

    [DllImport("libc", SetLastError = true)]
    static extern int mkfifo(string path, uint mode);
}
