using System.Net;
using System.Net.Sockets;
using System.Text;
using LibVLCSharp.Shared;

namespace StreamIso.Player;

/// <summary>
/// VLC's remote-control (rc) interface, as the catalog speaks it (catalog/internal/adapters/vlc): a TCP port
/// where each command line is answered by VLC's own reply text and a "> " prompt. libVLC has no rc of its own
/// (VLC's rc drives VLC's playlist, which a libVLC player is not part of), so this answers in VLC 3's words.
/// With no disc open the connection is closed at once, which the catalog reads as "no player".
/// </summary>
sealed class Rc
{
    readonly Settings settings;
    readonly Vlc vlc;
    readonly AudioClock audio;
    readonly Func<bool> open;
    readonly Func<bool> fromZero;

    /// <summary>
    /// open: whether a disc is. fromZero: whether libVLC counts its titles from 0 (a Blu-ray without its menus);
    /// here they always count from 1, as a DVD's.
    /// </summary>
    public Rc(Settings settings, Vlc vlc, AudioClock audio, Func<bool> open, Func<bool> fromZero)
    {
        this.settings = settings;
        this.vlc = vlc;
        this.audio = audio;
        this.open = open;
        this.fromZero = fromZero;
    }

    public void Start(CancellationToken stop)
    {
        var listener = new TcpListener(IPAddress.Any, settings.RcPort);
        listener.Start();
        stop.Register(listener.Stop);
        Log.Write($"rc on port {settings.RcPort}");
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop);
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    Log.Write("rc: " + e.Message);
                    await Task.Delay(200);
                    continue;
                }

                _ = Task.Run(() => Serve(client));
            }
        });
    }

    async Task Serve(TcpClient client)
    {
        using (client)
        {
            if (!open())
            {
                return;
            }

            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = false };
                await writer.WriteAsync("VLC media player 3.0 (StreamISO libVLC)\r\nCommand Line Interface initialized. Type `help' for help.\r\n> ");
                await writer.FlushAsync();
                using var idle = new CancellationTokenSource();
                while (true)
                {
                    idle.CancelAfter(Idle);
                    if (await reader.ReadLineAsync(idle.Token) is not { } line)
                    {
                        return;
                    }

                    var reply = Run(line.Trim());
                    if (reply is null)
                    {
                        return; // quit / logout
                    }

                    await writer.WriteAsync(reply + "> ");
                    await writer.FlushAsync();
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
            }
        }
    }

    // A connection that says nothing for this long is closed: the catalog's last a moment each.
    static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);

    /// <summary>The reply to one command (each line ending in CRLF), or null to close the connection.</summary>
    string? Run(string line)
    {
        var (command, arg) = line.IndexOf(' ') is var i and > 0 ? (line[..i], line[(i + 1)..].Trim()) : (line, "");
        var p = vlc.Player;
        var sb = new StringBuilder();
        void Say(string text) => sb.Append(text).Append("\r\n");

        try
        {
            switch (command)
            {
                case "status":
                    if (p.Media?.Mrl is { } mrl)
                    {
                        Say($"( new input: {mrl} )");
                    }

                    Say($"( audio volume: {audio.Volume} )");
                    Say($"( state {State(p.State)} )");
                    break;
                case "get_time":
                    Say(Seconds(p.Time));
                    break;
                case "get_length":
                    Say(Seconds(p.Length));
                    break;
                case "is_playing":
                    Say(p.IsPlaying ? "1" : "0");
                    break;
                case "pause":
                    if (p.State is VLCState.Playing or VLCState.Paused)
                    {
                        p.Pause(); // toggles, as VLC's rc
                    }
                    else if (p.State is VLCState.Ended or VLCState.Stopped)
                    {
                        p.Play();
                    }

                    break;
                case "play":
                    if (p.State == VLCState.Paused)
                    {
                        p.Pause();
                    }
                    else if (p.State != VLCState.Playing)
                    {
                        p.Play();
                    }

                    break;
                case "seek":
                    if (long.TryParse(arg, out var seconds))
                    {
                        p.Time = Math.Max(0, seconds) * 1000;
                        audio.Flush();
                    }

                    break;
                case "volume":
                    if (arg == "")
                    {
                        Say(audio.Volume.ToString());
                    }
                    else if (int.TryParse(arg, out var volume))
                    {
                        audio.Volume = Math.Clamp(volume, 0, 512);
                        Say($"( audio volume: {audio.Volume} )");
                    }

                    break;
                case "atrack":
                    if (arg == "")
                    {
                        Tracks(sb, "Audio Track", p.AudioTrackDescription, p.AudioTrack);
                    }
                    else if (int.TryParse(arg, out var a))
                    {
                        p.SetAudioTrack(a);
                    }

                    break;
                case "strack":
                    if (arg == "")
                    {
                        Tracks(sb, "Subtitle Track", p.SpuDescription, p.Spu);
                    }
                    else if (int.TryParse(arg, out var s))
                    {
                        p.SetSpu(s);
                    }

                    break;
                case "chapter":
                    if (arg == "")
                    {
                        Say($"Currently playing chapter {p.Chapter}/{p.ChapterCount}.");
                    }
                    else if (int.TryParse(arg, out var c))
                    {
                        p.Chapter = c;
                    }

                    break;
                case "rate":
                    // the playback speed (1 is normal): libVLC stretches the sound to it, keeping its pitch
                    if (arg == "")
                    {
                        Say(p.Rate.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else if (float.TryParse(arg, System.Globalization.NumberStyles.Float,
                                 System.Globalization.CultureInfo.InvariantCulture, out var rate))
                    {
                        p.SetRate(Math.Clamp(rate, 0.5f, 2f));
                        audio.Flush(); // the sound queued at the old speed
                    }

                    break;
                case "chapter_n":
                    p.NextChapter();
                    break;
                case "chapter_p":
                    p.PreviousChapter();
                    break;
                case "title":
                    if (arg == "")
                    {
                        Say($"Currently playing title {p.Title + (fromZero() ? 1 : 0)}/{p.TitleCount}.");
                    }
                    else if (int.TryParse(arg, out var t))
                    {
                        p.Title = fromZero() ? t - 1 : t; // title 0: dvdnav's menus (the Root menu of the part playing)
                    }

                    break;
                case "key" or "hotkey":
                    if (Navigation(arg) is { } mode)
                    {
                        p.Navigate((uint)mode);
                    }
                    else
                    {
                        Say($"unknown key {arg}");
                    }

                    break;
                case "quit" or "logout" or "exit":
                    return null;
                case "":
                    break;
                default:
                    Say($"Unknown command `{command}'. Type `help' for help.");
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Write($"rc '{line}' failed: {e.Message}");
        }

        return sb.ToString();
    }

    public static NavigationMode? Navigation(string key) => key.Replace("key-", "") switch
    {
        "nav-up" or "up" => NavigationMode.Up,
        "nav-down" or "down" => NavigationMode.Down,
        "nav-left" or "left" => NavigationMode.Left,
        "nav-right" or "right" => NavigationMode.Right,
        "nav-activate" or "activate" or "ok" => NavigationMode.Activate,
        "disc-menu" or "popup" => NavigationMode.Popup,
        _ => null,
    };

    static string Seconds(long ms) => (ms < 0 ? 0 : ms / 1000).ToString();

    static string State(VLCState state) => state switch
    {
        VLCState.Playing => "playing",
        VLCState.Paused => "paused",
        VLCState.Opening or VLCState.Buffering => "opening",
        _ => "stopped",
    };

    static void Tracks(StringBuilder sb, string name, LibVLCSharp.Shared.Structures.TrackDescription[] tracks, int selected)
    {
        sb.Append($"+----[ {name} ]\r\n");
        foreach (var t in tracks)
        {
            sb.Append($"| {t.Id} - {t.Name}{(t.Id == selected ? " *" : "")}\r\n");
        }

        sb.Append($"+----[ end of {name} ]\r\n");
    }
}
