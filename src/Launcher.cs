using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibVLCSharp.Shared;

namespace StreamIso.Player;

/// <summary>
/// Opens what the catalog asks for. It watches two files:
///   state/<n>/current   (its session's) a plain ISO path (a DVD, with menus), or "&lt;mode&gt;:&lt;path&gt;":
///                     bluray:&lt;iso&gt;   a Blu-ray image with its menus (libbluray; BD-J in Java); with the option
///                                     menus=off, its main title without them (DLNA, whose players cannot use menus)
///                     cd-s16l:&lt;bin&gt;  a raw audio CD image, little-endian samples (cd-s16b: big-endian)
///                     file:&lt;path&gt;    an ordinary audio file (CUE sheets that point at WAV/FLAC)
///                   empty or missing: close the disc.
///                   Then, a line each, the options to open it with: menu-language=&lt;code&gt;, audio-language=&lt;code&gt;, sub-language=&lt;code&gt;
///                   (none: no subtitles), the languages chosen for that disc (else the settings' apply).
///   state/<n>/command   "&lt;sequence&gt; &lt;command&gt;", for what the rc port cannot carry:
///                     popup        a Blu-ray's pop-up menu
///                     menu-title   a DVD's Title menu (a Blu-ray: its pop-up menu, see below)
/// Every disc opens paused: the catalog starts it once the browser can show and hear it.
/// </summary>
sealed class Launcher
{
    const int MaxRestarts = 3;
    readonly Settings settings;
    readonly Vlc vlc;
    readonly AudioClock audio;
    readonly string commandFile;
    string current = "";
    string lastCommand = "";
    volatile bool failed;
    int restarts;
    DateTime opened;

    public Launcher(Settings settings, Vlc vlc, AudioClock audio)
    {
        this.settings = settings;
        this.vlc = vlc;
        this.audio = audio;
        commandFile = settings.CommandFile;
        vlc.Failed += () => failed = true;
    }

    /// <summary>A disc is open (the rc port answers).</summary>
    public bool IsOpen { get; private set; }

    public void Start(CancellationToken stop)
    {
        lastCommand = ReadLine(commandFile); // a command written before this start belongs to an earlier disc
        new Thread(() => Run(stop)) { IsBackground = true, Name = "launcher" }.Start();
        Log.Write($"session {settings.Session}: watching {settings.StateFile}");
    }

    void Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                Step();
            }
            catch (Exception e)
            {
                Log.Write("launcher: " + e.Message);
            }

            Thread.Sleep(300);
        }
    }

    void Step()
    {
        var want = ReadState(settings.StateFile);
        if (want != current)
        {
            current = want;
            restarts = 0;
            Close();
            if (want != "")
            {
                OpenMedia(want);
            }
            else
            {
                Log.Write("stopped");
            }
        }
        else if (failed && IsOpen)
        {
            // libVLC gave up on the disc. Open it again (paused, as always), a few times at most; a disc that
            // played for a minute resets the count.
            if (DateTime.UtcNow - opened > TimeSpan.FromMinutes(1))
            {
                restarts = 0;
            }

            Close();
            if (restarts < MaxRestarts)
            {
                restarts++;
                Log.Write($"the disc failed; opening it again ({restarts}/{MaxRestarts})");
                OpenMedia(current);
            }
            else
            {
                Log.Write($"the disc failed {MaxRestarts} times; waiting for another one");
            }
        }

        var line = ReadLine(commandFile);
        if (line != lastCommand)
        {
            lastCommand = line;
            if (IsOpen && line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var command, ..])
            {
                Command(command);
            }
        }
    }

    void Close()
    {
        if (IsOpen)
        {
            IsOpen = false;
            vlc.Close();
            audio.Flush();
        }

        failed = false;
    }

    // The options a disc may be opened with, from the lines after its path (see the summary above).
    static readonly Regex MediaOption = new("^((menu-language|audio-language)=[a-z]{2,3}|sub-language=([a-z]{2,3}|none))$");

    /// <summary>A Blu-ray opened without its menus: straight in a title.</summary>
    public bool NoMenus { get; private set; }

    // The number of an option line such as "title=3"; 0 when there is none.
    static int Number(string[] lines, string name) =>
        lines.Skip(1).Where(l => Regex.IsMatch(l, $"^{name}=[0-9]{{1,6}}$")).Select(l => int.Parse(l[(name.Length + 1)..])).FirstOrDefault();

    void OpenMedia(string state)
    {
        NoMenus = false;
        var lines = state.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var want = lines.Length > 0 ? lines[0] : "";
        var (mode, target, fourcc) = want switch
        {
            _ when want.StartsWith("bluray:") => ("bluray", want[7..], ""),
            _ when want.StartsWith("cd-s16l:") => ("cd", want[8..], "s16l"),
            _ when want.StartsWith("cd-s16b:") => ("cd", want[8..], "s16b"),
            _ when want.StartsWith("file:") => ("file", want[5..], ""),
            _ => ("dvd", want, ""),
        };

        if (!target.StartsWith(settings.MediaPrefix) || target.Contains("/../") || !File.Exists(target))
        {
            Log.Write("path refused or missing: " + want);
            return;
        }

        ApplyTuning();
        Log.Write($"opening ({mode}): {target}");
        // A plain name for VLC's MRL: the real path may hold any character.
        var ext = Regex.Replace(Path.GetExtension(target).TrimStart('.'), "[^A-Za-z0-9]", "");
        var link = Path.Combine(Path.GetTempPath(), $"session-{settings.Session}-media." + (ext == "" ? "bin" : ext)); // each session its own
        File.Delete(link);
        File.CreateSymbolicLink(link, target);

        var options = new List<string>();
        string mrl;
        var firstTitle = false;
        switch (mode)
        {
            case "bluray":
                BlurayTracks(target, link);
                mrl = "bluray://" + link;
                options.Add(":start-paused");
                options.AddRange(lines.Skip(1).Where(l => MediaOption.IsMatch(l)).Select(l => ":" + l));
                if (lines.Skip(1).Contains("menus=off"))
                {
                    options.Add(":no-bluray-menu");
                    NoMenus = true;
                    // Opened right where it is to play: a jump while paused, before the first play, upsets libVLC's
                    // clock, and the sound is dropped as too late.
                    if (Number(lines, "title") is > 0 and var title)
                    {
                        mrl += $"#{title - 1}"; // libVLC counts them from 0 here
                        firstTitle = title == 1;
                        if (Number(lines, "chapter") is > 1 and var chapter)
                        {
                            mrl += $":{chapter - 1}";
                        }
                    }

                    if (Number(lines, "start") is > 0 and var start)
                    {
                        options.Add(":start-time=" + start);
                    }
                }

                break;
            case "cd":
                mrl = "file://" + link;
                options.AddRange([":start-paused", ":demux=rawaud", ":rawaud-channels=2", ":rawaud-samplerate=44100", ":rawaud-fourcc=" + fourcc]);
                break;
            case "file":
                mrl = "file://" + link;
                break;
            default:
                mrl = "dvdnav://" + link;
                options.Add(":start-paused");
                foreach (var line in lines.Skip(1))
                {
                    if (MediaOption.IsMatch(line))
                    {
                        options.Add(":" + line);
                    }
                    else
                    {
                        Log.Write("option refused: " + line);
                    }
                }

                break;
        }

        audio.Flush();
        Log.Write("options: " + string.Join(" ", options));
        vlc.Open(mrl, options, firstTitle);
        IsOpen = true;
        opened = DateTime.UtcNow;
    }

    // Takes the settings in the catalog's file, if they changed since the last disc. libVLC starts again when
    // the options it takes only at its start changed; the stream takes the others with its next picture.
    void ApplyTuning()
    {
        var old = settings.Tuning;
        var tuning = Tuning.Read(settings.TuningFile, old);
        Gpu.Check(tuning); // again, when it was off or failed
        if (tuning == old)
        {
            return;
        }

        settings.Tuning = tuning;
        Log.Write("settings: " + tuning);
        if (!tuning.VlcOptions().SequenceEqual(old.VlcOptions()))
        {
            vlc.Rebuild(settings.VlcOptions());
        }
    }

    void Command(string command)
    {
        var p = vlc.Player;
        Log.Write("command " + command);
        if (command == "popup")
        {
            p.Navigate((uint)NavigationMode.Popup);
        }
        else if (command == "menu-title")
        {
            if (current.StartsWith("bluray:"))
            {
                // libVLC has no call for a Blu-ray's top menu; most discs offer the way back in the pop-up one.
                p.Navigate((uint)NavigationMode.Popup);
            }
            else
            {
                DvdTitleMenu();
            }
        }
        else
        {
            Log.Write("unknown command " + command);
        }
    }

    // dvdnav's title 0 is the menus; its chapter 2 is the Title menu, the disc's main menu.
    void DvdTitleMenu()
    {
        var p = vlc.Player;
        if (p.Title != 0)
        {
            p.Title = 0;
            Thread.Sleep(300);
        }

        p.Chapter = 2;
    }

    // The audio and subtitle languages of a Blu-ray's main title, for the catalog's track lists: with menus,
    // VLC names every track after the disc's first clip. Written to PLAYER_INFO/<session>/bluray-tracks.json:
    //   {"iso": "<path>", "audio": ["eng", "fra", ...], "subtitles": ["eng", ...]}
    void BlurayTracks(string iso, string link)
    {
        Directory.CreateDirectory(settings.PlayerInfo);
        try
        {
            var start = new ProcessStartInfo("bd_list_titles") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add("-l");
            start.ArgumentList.Add(link);
            using var process = Process.Start(start)!;
            process.ErrorDataReceived += (_, _) => { }; // read, or the program stops once the pipe is full
            process.BeginErrorReadLine();
            var reading = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill(true); // a disc that cannot be read
                throw new TimeoutException("bd_list_titles took too long");
            }

            var output = reading.GetAwaiter().GetResult();

            string? main = null, index = null, aud = "", pg = "";
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith("Main title:"))
                {
                    main = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2);
                }
                else if (line.StartsWith("index:"))
                {
                    index = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
                }
                else if (index != null && index == main && line.StartsWith("\tAUD:"))
                {
                    aud = line[5..];
                }
                else if (index != null && index == main && line.StartsWith("\tPG :"))
                {
                    pg = line[5..];
                }
            }

            static string[] Codes(string s) =>
                s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(c => Regex.IsMatch(c, "^[a-z][a-z][a-z]?$")).ToArray();
            var json = JsonSerializer.Serialize(new { iso, audio = Codes(aud), subtitles = Codes(pg) });
            var output2 = Path.Combine(settings.PlayerInfo, "bluray-tracks.json");
            File.WriteAllText(output2 + ".tmp", json + "\n");
            File.Move(output2 + ".tmp", output2, true);
            Log.Write("Blu-ray tracks: " + json);
        }
        catch (Exception e)
        {
            Log.Write("Blu-ray tracks: " + e.Message);
        }
    }

    // The whole state file, its lines without their spaces at the ends.
    static string ReadState(string path)
    {
        try
        {
            return string.Join('\n', File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l != ""));
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    static string ReadLine(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            return reader.ReadLine() ?? "";
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }
}
