// streamiso-player: StreamISO's player, with no window and no X server. libVLC decodes the disc straight into
// memory, and this program encodes and streams it over WebRTC itself. It plays several discs at once, a session
// each (1, 2...), each with its own libVLC and encoder: as many as the catalog's settings say ("sessions" in
// state/settings.json), made as soon as they say more. The catalog drives a session through:
//   - its state files (state/<n>/current, state/<n>/command);
//   - its remote-control port (4212 for session 1, 4213 for session 2...), which speaks VLC's rc commands;
//   - the web port: each session's stream page, and the admin calls for HLS and the picture size (/<n>/...).
// A session is never taken away while the player runs: with fewer in the settings, the catalog stops offering
// the ones past them, which idle.
// See README.md.

using StreamIso.Player;

LogBook.Install(); // the last lines, for the catalog's Logs screen (GET /api/log)
var settings = Settings.FromEnvironment();
var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
// docker stop: the discs and the encoders close, instead of being cut
using var terminated = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, signal => { signal.Cancel = true; stop.Cancel(); });

Gpu.Start(settings);

var ports = new RtcPorts(settings.RtcPortFirst, settings.RtcPortLast);
var gate = new object();
var launchers = new List<Launcher>();
var streams = new List<Broadcaster>();
var players = new List<Vlc>();

int Playing()
{
    lock (gate)
    {
        return launchers.Count(l => l.IsOpen);
    }
}

Broadcaster? Stream(int n)
{
    lock (gate)
    {
        return n >= 1 && n <= streams.Count ? streams[n - 1] : null;
    }
}

void AddSession()
{
    var n = streams.Count + 1;
    var own = settings.ForSession(n);
    var vlc = new Vlc(own);
    var audio = new AudioClock();
    vlc.Sound += audio.Write;
    vlc.SoundPaused += audio.Pause;
    vlc.SoundResumed += audio.Resume;
    vlc.SoundFlushed += audio.Flush;
    var stream = new Broadcaster(own, vlc, audio, ports, Playing);
    var launcher = new Launcher(own, vlc, audio);
    var rc = new Rc(own, vlc, audio, () => launcher.IsOpen, () => launcher.NoMenus);

    // The remote's keys from the stream page's data channel (only with an older catalog: see ViewerTokens). Arrows and OK move in the disc's menus.
    stream.Key += key =>
    {
        if (!launcher.IsOpen)
        {
            return;
        }

        var p = vlc.Player;
        switch (key)
        {
            case "pause":
                p.Pause();
                break;
            default:
                if (Rc.Navigation(key) is { } mode)
                {
                    p.Navigate((uint)mode);
                }

                break;
        }
    };

    audio.Start(stop.Token);
    stream.Start(stop.Token);
    launcher.Start(stop.Token);
    rc.Start(stop.Token);
    lock (gate)
    {
        players.Add(vlc);
        streams.Add(stream);
        launchers.Add(launcher);
    }
}

// As many sessions as the settings say, and more whenever they say more.
void Grow()
{
    var want = Tuning.Read(settings.TuningFile, settings.Tuning).Sessions;
    while (streams.Count < want)
    {
        AddSession();
        Log.Write($"{streams.Count} sessions");
    }
}

Grow();
new Web(settings, Stream).Start(stop.Token);
Log.Write($"ready: {(settings.Tuning.Fps > 0 ? $"at most {settings.Tuning.Fps}" : "the disc's")} fps, screen {settings.ScreenWidth}x{settings.ScreenHeight}, "
    + $"WebRTC on UDP {settings.RtcPortFirst}-{settings.RtcPortLast} at {string.Join(", ", settings.ServerIps)}");

try
{
    while (!stop.IsCancellationRequested)
    {
        await Task.Delay(2000, stop.Token);
        try
        {
            Grow();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Write("sessions: " + e.Message);
        }
    }
}
catch (TaskCanceledException)
{
}

foreach (var stream in streams)
{
    stream.Hls.Stop();
}

foreach (var vlc in players)
{
    vlc.Dispose();
}

Log.Write("stopped");
