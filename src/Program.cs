// streamiso-player: StreamISO's player, with no window and no X server. libVLC decodes the disc straight into
// memory, and this program encodes and streams it over WebRTC itself. The catalog drives it through:
//   - the state files (state/current, state/command);
//   - a remote-control port (4212) that speaks VLC's rc commands;
//   - the web port: the stream page, and the admin calls for HLS and the picture size.
// See player/README.md.

using LibVLCSharp.Shared;
using StreamIso.Player;

var settings = Settings.FromEnvironment();
var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();

using var vlc = new Vlc(settings);
var audio = new AudioClock();
vlc.Sound += audio.Write;
vlc.SoundPaused += audio.Pause;
vlc.SoundResumed += audio.Resume;
vlc.SoundFlushed += audio.Flush;
var stream = new Broadcaster(settings, vlc, audio);
var launcher = new Launcher(settings, vlc, audio);
var rc = new Rc(settings, vlc, audio, () => launcher.IsOpen);
var web = new Web(settings, stream);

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
web.Start(stop.Token);
Log.Write($"ready: {settings.Tuning.Fps} fps, screen {settings.ScreenWidth}x{settings.ScreenHeight}, "
    + $"WebRTC on UDP {settings.RtcPortFirst}-{settings.RtcPortLast} at {string.Join(", ", settings.ServerIps)}");

try
{
    await Task.Delay(Timeout.Infinite, stop.Token);
}
catch (TaskCanceledException)
{
}

stream.Hls.Stop();
Log.Write("stopped");
