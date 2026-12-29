using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LibVLCSharp.Shared;

namespace StreamIso.Player;

/// <summary>
/// libVLC with no window: it plays a disc (DVD menus through libdvdnav, Blu-ray through libbluray) and hands out
/// what it decodes. Pictures are 32-bit BGRX with their display aspect; sound is signed 16-bit stereo at 48 kHz.
/// The menu highlights and subtitles are already drawn into the pictures.
/// </summary>
sealed class Vlc : IDisposable
{
    LibVLC libVlc;
    MediaPlayer player;
    readonly object gate = new();
    readonly object rebuildGate = new(); // the pump asks the player about the picture while it may be rebuilt
    IntPtr buffer;
    int width, height;

    // Three pictures in turn: libVLC writes one while the pump may still encode another.
    readonly (byte[]? Pixels, int Width, int Height)[] pool = new (byte[]?, int, int)[3];
    int latest = -1, inUse = -1;
    readonly AutoResetEvent shown = new(false);
    TimeSpan shownAt;

    // libVLC calls these from its own threads; the delegates must stay referenced while it plays.
    readonly MediaPlayer.LibVLCVideoFormatCb formatCb;
    readonly MediaPlayer.LibVLCVideoCleanupCb cleanupCb;
    readonly MediaPlayer.LibVLCVideoLockCb lockCb;
    readonly MediaPlayer.LibVLCVideoDisplayCb displayCb;
    readonly MediaPlayer.LibVLCAudioPlayCb playCb;
    readonly MediaPlayer.LibVLCAudioPauseCb pauseCb;
    readonly MediaPlayer.LibVLCAudioResumeCb resumeCb;
    readonly MediaPlayer.LibVLCAudioFlushCb flushCb;
    readonly MediaPlayer.LibVLCAudioDrainCb drainCb;

    /// <summary>
    /// Called on libVLC's audio thread with interleaved stereo samples and the time the first one is due, on
    /// libVLC's clock (<see cref="Clock"/>, microseconds). libVLC hands sound over ahead of that time.
    /// </summary>
    public event Action<short[], long>? Sound;

    /// <summary>libVLC paused or resumed the sound, or dropped what it had handed over (a seek).</summary>
    public event Action? SoundPaused, SoundResumed, SoundFlushed;

    [DllImport("libvlc.so.5", EntryPoint = "libvlc_clock")]
    static extern long LibVlcClock();

    /// <summary>libVLC's clock, in microseconds: the one its sound timestamps and its picture display use.</summary>
    public static long Clock() => LibVlcClock();

    /// <summary>Called when the picture's stored size or its display aspect may have changed.</summary>
    public event Action? ShapeChanged;

    /// <summary>libVLC could not go on playing the disc.</summary>
    public event Action? Failed;

    static readonly Lazy<bool> Loaded = new(() =>
    {
        // LibVLCSharp looks for "libvlc.so", which only Debian's -dev package has: point it at libvlc.so.5.
        NativeLibrary.SetDllImportResolver(typeof(Core).Assembly, (name, assembly, path) =>
            name == "libvlc" && NativeLibrary.TryLoad("libvlc.so.5", assembly, path, out var handle) ? handle : IntPtr.Zero);
        Core.Initialize();
        return true;
    });

    /// <summary>One for each session, each with its own libVLC.</summary>
    public Vlc(Settings settings)
    {
        _ = Loaded.Value; // once for all the sessions

        formatCb = Format;
        cleanupCb = (ref IntPtr _) => { };
        lockCb = Lock;
        displayCb = Display;
        playCb = PlaySound;
        pauseCb = (_, _) => SoundPaused?.Invoke();
        resumeCb = (_, _) => SoundResumed?.Invoke();
        flushCb = (_, _) => SoundFlushed?.Invoke();
        drainCb = _ => { };
        (libVlc, player) = Build(settings.VlcOptions());
    }

    /// <summary>
    /// Starts libVLC again with other options (the deinterlacing and the DVD languages, which libVLC takes only
    /// when it starts). Only with no disc open.
    /// </summary>
    public void Rebuild(string[] options)
    {
        lock (rebuildGate)
        {
            player.Stop();
            player.Dispose();
            libVlc.Dispose();
            (libVlc, player) = Build(options);
        }

        Clear();
    }

    (LibVLC, MediaPlayer) Build(string[] options)
    {
        var libVlc = new LibVLC(options);
        libVlc.Log += (_, e) =>
        {
            if (e.Level >= (Environment.GetEnvironmentVariable("VLC_LOG") == "debug" ? LogLevel.Debug : LogLevel.Warning))
            {
                Console.WriteLine($"[vlc] {e.Module}: {e.Message}");
            }
        };
        var player = new MediaPlayer(libVlc);
        player.SetVideoFormatCallbacks(formatCb, cleanupCb);
        player.SetVideoCallbacks(lockCb, null, displayCb);
        player.SetAudioFormat("S16N", 48000, 2);
        player.SetAudioCallbacks(playCb, pauseCb, resumeCb, flushCb, drainCb);

        // A DVD makes a new video stream for each part (menus, each title); each may have its own aspect.
        player.ESSelected += (_, e) =>
        {
            if (e.Type == TrackType.Video)
            {
                ShapeChanged?.Invoke();
            }
        };
        player.EncounteredError += (_, _) => Failed?.Invoke();
        return (libVlc, player);
    }

    public MediaPlayer Player => player;

    public LibVLC LibVlc => libVlc;

    /// <summary>
    /// Opens a disc. firstTitle: at its title 0, which libVLC does not take from the MRL (its "#0" counts as none,
    /// and a Blu-ray then opens at its longest title). Asked for before libVLC has read the disc, it waits in line
    /// ahead of the chapter or the time to start at, as another title of the MRL would.
    /// </summary>
    public void Open(string mrl, IEnumerable<string> options, bool firstTitle = false)
    {
        Clear();
        using var media = new Media(libVlc, mrl, FromType.FromLocation);
        foreach (var option in options)
        {
            media.AddOption(option);
        }

        player.Play(media);
        if (firstTitle)
        {
            player.Title = 0;
        }
    }

    public void Close()
    {
        player.Stop();
        Clear();
    }

    void Clear()
    {
        lock (gate)
        {
            latest = -1;
        }

        ShapeChanged?.Invoke();
    }

    /// <summary>Waits until libVLC shows a picture, at most this long; false when it showed none.</summary>
    public bool WaitPicture(TimeSpan most) => shown.WaitOne(most);

    /// <summary>The clock of the pictures' times (see <see cref="Take"/>).</summary>
    public static TimeSpan Now => Stopwatch.GetElapsedTime(0);

    /// <summary>
    /// The latest picture and when libVLC showed it, or null before the first one (or with no video: audio CDs). It stays valid until
    /// the next call: libVLC does not write into it meanwhile. When the disc goes from one video to another (its menu to
    /// an episode), the last picture stays until the new video shows its first.
    /// </summary>
    public (byte[]? Pixels, int Width, int Height, TimeSpan At) Take()
    {
        lock (gate)
        {
            inUse = latest;
            return latest < 0 ? (null, 0, 0, default) : (pool[latest].Pixels, pool[latest].Width, pool[latest].Height, shownAt);
        }
    }

    /// <summary>
    /// Display aspect (width / height) of the current video stream, from its sample aspect ratio: a DVD stores
    /// 720x480 or 720x576 with non-square pixels, flagged 4:3 or 16:9. And its pictures a second (23.976 for most
    /// films on Blu-ray). 0 when libVLC does not know yet. width and height are the picture's (see <see cref="Take"/>): on
    /// a disc that opened paused, libVLC lists the stream with its sample aspect ratio but still without its size.
    /// </summary>
    public (double Aspect, double Fps) Shape(int width, int height)
    {
        lock (rebuildGate)
        {
            return ShapeOf(player, width, height);
        }
    }

    static (double Aspect, double Fps) ShapeOf(MediaPlayer player, int width, int height)
    {
        var media = player.Media;
        if (media is null)
        {
            return (0, 0);
        }

        var selected = player.VideoTrack;
        MediaTrack? best = null;
        foreach (var track in media.Tracks)
        {
            if (track.TrackType != TrackType.Video || track.Data.Video.SarDen == 0)
            {
                continue;
            }

            if (track.Id == selected)
            {
                best = track;
                break;
            }

            if (best is null || track.Id > best.Value.Id)
            {
                best = track; // the newest stream, when the selected one is not listed
            }
        }

        if (best is not { } t)
        {
            return (0, 0);
        }

        var v = t.Data.Video;
        var (w, h) = v.Height == 0 ? (width, height) : ((int)v.Width, (int)v.Height);
        return ((double)w * v.SarNum / (h * (double)v.SarDen), v.FrameRateDen == 0 ? 0 : (double)v.FrameRateNum / v.FrameRateDen);
    }

    uint Format(ref IntPtr opaque, IntPtr chroma, ref uint w, ref uint h, ref uint pitches, ref uint lines)
    {
        Marshal.Copy(Encoding.ASCII.GetBytes("RV32"), 0, chroma, 4);
        lock (gate)
        {
            width = (int)w;
            height = (int)h;
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }

            buffer = Marshal.AllocHGlobal(width * height * 4);
        }

        pitches = w * 4;
        lines = h;
        ShapeChanged?.Invoke();
        return 1;
    }

    IntPtr Lock(IntPtr opaque, IntPtr planes)
    {
        Marshal.WriteIntPtr(planes, buffer);
        return IntPtr.Zero;
    }

    void Display(IntPtr opaque, IntPtr picture)
    {
        lock (gate)
        {
            var slot = 0;
            while (slot == latest || slot == inUse)
            {
                slot++;
            }

            var size = width * height * 4;
            var target = pool[slot].Pixels is { } old && old.Length == size ? old : new byte[size];
            pool[slot] = (target, width, height);
            Marshal.Copy(buffer, target, 0, size);
            latest = slot;
            shownAt = Now;
        }

        shown.Set();
    }

    void PlaySound(IntPtr data, IntPtr samples, uint count, long pts)
    {
        var pcm = new short[count * 2];
        Marshal.Copy(samples, pcm, 0, pcm.Length);
        Sound?.Invoke(pcm, pts);
    }

    public void Dispose()
    {
        player.Stop();
        player.Dispose();
        libVlc.Dispose();
    }
}
