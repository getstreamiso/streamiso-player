using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StreamIso.Player;

/// <summary>
/// What a Blu-ray holds, read with libbluray for the catalog: its titles with their chapters, sound and subtitles
/// (GET /api/bluray), a still of a title (GET /api/bluray/still) and the sound of a piece of one (GET /api/bluray/sound). The titles are the list libVLC's bluray module
/// makes without the disc's menus (the same call and shortest length), so a title's place in it is the number to
/// play it by (see Rc.cs).
/// </summary>
static class Bluray
{
    const string Lib = "libbluray.so.2";
    const byte RelevantTitles = 3; // TITLES_RELEVANT: no duplicates, no loops
    const uint ShortestTitle = 60; // seconds, as modules/access/bluray.c

    [DllImport(Lib)] static extern IntPtr bd_open([MarshalAs(UnmanagedType.LPUTF8Str)] string device, IntPtr keyfile);
    [DllImport(Lib)] static extern void bd_close(IntPtr bd);
    [DllImport(Lib)] static extern uint bd_get_titles(IntPtr bd, byte flags, uint minLength);
    [DllImport(Lib)] static extern IntPtr bd_get_title_info(IntPtr bd, uint index, uint angle);
    [DllImport(Lib)] static extern void bd_free_title_info(IntPtr info);

    // libbluray's structures (bluray.h), as laid out on 64-bit machines.
    [StructLayout(LayoutKind.Sequential)]
    struct TitleInfo
    {
        public uint Index, Playlist;
        public ulong Duration;
        public uint Clips;
        public byte Angles;
        public uint Chapters, Marks;
        public IntPtr ClipList, ChapterList, MarkList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Chapter
    {
        public uint Index;
        public ulong Start, Duration, Offset;
        public uint Clip;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Clip
    {
        public uint Packets;
        public byte StillMode;
        public ushort StillTime;
        public byte Video, Audio, Subtitles, Menus, SecondAudio, SecondVideo;
        public IntPtr VideoList, AudioList, SubtitleList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Stream
    {
        public byte Coding, Format, Rate, Charset, Lang0, Lang1, Lang2, Lang3;
        public ushort Pid;
        public byte Aspect, Subpath;

        public readonly string Lang => Lang0 == 0 ? "" : new string([(char)Lang0, (char)Lang1, (char)Lang2]);
    }

    /// <summary>The titles of the image at path, null when it is no Blu-ray libbluray opens.</summary>
    public static object? Titles(string path)
    {
        var bd = bd_open(path, IntPtr.Zero);
        if (bd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var titles = new List<object>();
            var count = bd_get_titles(bd, RelevantTitles, ShortestTitle);
            for (uint i = 0; i < count; i++)
            {
                var info = bd_get_title_info(bd, i, 0);
                if (info == IntPtr.Zero)
                {
                    titles.Add(new { duration = 0 }); // keeps the next ones' numbers
                    continue;
                }

                try
                {
                    titles.Add(Title(Marshal.PtrToStructure<TitleInfo>(info)));
                }
                finally
                {
                    bd_free_title_info(info);
                }
            }

            return new { titles };
        }
        finally
        {
            bd_close(bd);
        }
    }

    static object Title(TitleInfo t)
    {
        var clip = t.Clips > 0 ? Marshal.PtrToStructure<Clip>(t.ClipList) : default;
        var video = List<Stream>(clip.VideoList, clip.Video).FirstOrDefault();
        var (width, height, scan) = video.Format switch
        {
            1 => (720, 480, "480i"),
            2 => (720, 576, "576i"),
            3 => (720, 480, "480p"),
            4 => (1920, 1080, "1080i"),
            5 => (1280, 720, "720p"),
            6 => (1920, 1080, "1080p"),
            7 => (720, 576, "576p"),
            8 => (3840, 2160, "2160p"),
            _ => (0, 0, ""),
        };
        return new
        {
            playlist = t.Playlist,
            duration = t.Duration / 90000.0, // a 90 kHz clock
            angles = t.Angles,
            clips = t.Clips,
            chapters = List<Chapter>(t.ChapterList, t.Chapters).Select(c => c.Start / 90000.0).ToArray(),
            video = new
            {
                codec = video.Coding switch { 0x1B => "H.264", 0xEA => "VC-1", 0x02 => "MPEG-2", 0x01 => "MPEG-1", 0x24 => "HEVC", _ => "" },
                standard = scan,
                aspect = video.Aspect switch { 2 => "4:3", 3 => "16:9", _ => "" },
                width,
                height,
            },
            audio = List<Stream>(clip.AudioList, clip.Audio).Select(a => new
            {
                codec = a.Coding switch
                {
                    0x80 => "LPCM", 0x81 => "AC-3", 0x82 => "DTS", 0x83 => "TrueHD", 0x84 => "E-AC-3", 0x85 => "DTS-HD", 0x86 => "DTS-HD MA",
                    0x03 or 0x04 => "MPEG", _ => "",
                },
                channels = a.Format switch { 1 => 1, 3 => 2, 6 or 12 => 6, _ => 0 },
                lang = a.Lang,
                pid = a.Pid, // the number VLC gives the track
            }).ToArray(),
            subtitles = List<Stream>(clip.SubtitleList, clip.Subtitles).Select(s => new { lang = s.Lang, pid = s.Pid }).ToArray(),
        };
    }

    static T[] List<T>(IntPtr at, uint count) where T : struct =>
        at == IntPtr.Zero ? [] : Enumerable.Range(0, (int)count).Select(i => Marshal.PtrToStructure<T>(at + i * Marshal.SizeOf<T>())).ToArray();

    /// <summary>A small JPEG of a playlist at a time in seconds, null when there is no picture there.</summary>
    public static byte[]? Still(string path, uint playlist, double at)
    {
        return Ffmpeg(path, playlist, at, 25,
            "-an", "-sn", "-vf", "yadif=deint=interlaced,thumbnail=24,scale=320:-2,setsar=1", "-frames:v", "1", "-c:v", "mjpeg", "-q:v", "5",
            "-f", "image2pipe");
    }

    /// <summary>
    /// The sound of a playlist from a time on, for some seconds: 16-bit mono samples, rate of them a second; null when
    /// there is none. It reads that piece of the disc whole, so it may take minutes.
    /// </summary>
    public static byte[]? Sound(string path, uint playlist, double at, double seconds, int rate) =>
        Ffmpeg(path, playlist, at, 900,
            "-map", "0:a:0", "-vn", "-sn", "-t", Text(seconds), "-ac", "1", "-ar", rate.ToString(), "-c:a", "pcm_s16le", "-f", "s16le");

    static string Text(double seconds) => seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    // What ffmpeg makes of a playlist from a time on, null for nothing; stopped after limit seconds.
    static byte[]? Ffmpeg(string path, uint playlist, double at, int limit, params string[] output)
    {
        // nice: a disc playing goes first
        var start = new ProcessStartInfo("nice") { RedirectStandardOutput = true, UseShellExecute = false };
        string[] input = ["-n", "15", "ffmpeg", "-nostdin", "-loglevel", "quiet", "-threads", "2", "-playlist", playlist.ToString(),
            "-ss", Text(at), "-i", "bluray:" + path];
        foreach (var arg in (string[])[.. input, .. output, "pipe:1"])
        {
            start.ArgumentList.Add(arg);
        }

        using var ffmpeg = Process.Start(start)!;
        using var stuck = new Timer(_ => { try { ffmpeg.Kill(true); } catch (InvalidOperationException) { } }, null, limit * 1000, Timeout.Infinite);
        using var made = new MemoryStream();
        ffmpeg.StandardOutput.BaseStream.CopyTo(made);
        ffmpeg.WaitForExit();
        return made.Length > 0 ? made.ToArray() : null;
    }
}
