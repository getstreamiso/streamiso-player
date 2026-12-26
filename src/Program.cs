// streamiso-player: StreamISO's player, with no window and no X server. libVLC decodes the disc straight into
// memory, and this program encodes and streams it over WebRTC itself. It plays up to PLAYER_SESSIONS discs at
// once, a session each (1, 2...), each with its own libVLC and encoder. The catalog drives a session through:
//   - its state files (state/<n>/current, state/<n>/command);
//   - its remote-control port (4212 for session 1, 4213 for session 2...), which speaks VLC's rc commands;
//   - the web port: each session's stream page, and the admin calls for HLS and the picture size (/<n>/...).
// See README.md.

using StreamIso.Player;

var settings = Settings.FromEnvironment();
var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();

var ports = new RtcPorts(settings.RtcPortFirst, settings.RtcPortLast);
var launchers = new List<Launcher>();
var streams = new List<Broadcaster>();
var players = new List<Vlc>();
int Playing() => launchers.Count(l => l.IsOpen);

for (var n = 1; n <= settings.Sessions; n++)
{
    var own = settings.ForSession(n);
    var vlc = new Vlc(own);
    var audio = new AudioClock();
    vlc.Sound += audio.Write;
    vlc.SoundPaused += audio.Pause;
    vlc.SoundResumed += audio.Resume;
    vlc.SoundFlushed += audio.Flush;
    var stream = new Broadcaster(own, vlc, audio, ports, Playing);
    var launcher = new Launcher(own, vlc, audio);
    var rc = new Rc(own, vlc, audio, () => launcher.IsOpen);

    // The remote's keys from the stream page's data channel. Arrows and OK move in the disc's menus.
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
    players.Add(vlc);
    streams.Add(stream);
    launchers.Add(launcher);
}

new Web(settings, streams).Start(stop.Token);
Log.Write($"ready: {settings.Sessions} sessions, {settings.Tuning.Fps} fps, screen {settings.ScreenWidth}x{settings.ScreenHeight}, "
    + $"WebRTC on UDP {settings.RtcPortFirst}-{settings.RtcPortLast} at {string.Join(", ", settings.ServerIps)}");

try
{
    await Task.Delay(Timeout.Infinite, stop.Token);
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
