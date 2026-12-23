using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace StreamIso.Player;

/// <summary>
/// The picture and sound the browsers get:
///
///   libVLC ─┬─ pictures ─ (fixed rate, the last one repeated on still menus) ─ ffmpeg/x264 ─ H.264 ─┬─ WebRTC viewers
///           │                                                                                    └─ HLS (on demand)
///           └─ sound ─ AudioClock (steady 20 ms) ─┬─ Opus ─ WebRTC viewers
///                                                 └─ PCM ─ HLS
///
/// Each viewer has its own peer connection on one UDP port of RTC_PORTS, and a data channel for the remote.
/// </summary>
sealed class Broadcaster
{
    readonly Settings settings;
    readonly Vlc vlc;
    readonly AudioEncoder opus = new();
    readonly ConcurrentDictionary<RTCPeerConnection, int> viewers = new();
    readonly object portGate = new();
    int nextPort;
    VideoEncoder? video;
    volatile bool reshape = true;
    volatile bool keyframeWanted;

    /// <summary>Keys from a viewer's data channel ("up", "down", "left", "right", "ok").</summary>
    public event Action<string>? Key;

    public Hls Hls { get; }

    /// <summary>The largest picture sent; the catalog sets it (POST /api/room/screen).</summary>
    public (int Width, int Height) Screen { get; set; }

    public Broadcaster(Settings settings, Vlc vlc, AudioClock audio)
    {
        this.settings = settings;
        this.vlc = vlc;
        nextPort = settings.RtcPortFirst;
        Screen = (settings.ScreenWidth, settings.ScreenHeight);
        Hls = new Hls(settings);
        vlc.ShapeChanged += () => reshape = true;
        audio.Frame += frame =>
        {
            if (!viewers.IsEmpty)
            {
                opus.Write(frame);
            }

            Hls.WriteAudio(frame);
        };
        opus.Packet += (packet, duration) =>
        {
            foreach (var pc in viewers.Keys)
            {
                if (pc.connectionState == RTCPeerConnectionState.connected)
                {
                    pc.SendAudio(duration, packet);
                }
            }
        };
    }

    public int ViewerCount => viewers.Count;

    public void Start(CancellationToken stop)
    {
        new Thread(() => Pump(stop)) { IsBackground = true, Name = "frame-pump" }.Start();
    }

    // Feeds the encoder at a fixed rate with the latest picture, and replaces the encoder when the picture's size
    // or display aspect changes. With nobody watching, nothing is encoded.
    void Pump(CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        var next = clock.Elapsed;
        var tick = 0;
        byte[]? black = null;
        while (!stop.IsCancellationRequested)
        {
            var tuning = settings.Tuning;
            var period = TimeSpan.FromSeconds(1.0 / tuning.Fps);
            next += period;
            var wait = next - clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                Thread.Sleep(wait);
            }
            else if (wait < -period * 5)
            {
                next = clock.Elapsed; // fell far behind: do not try to catch up
            }

            if (viewers.IsEmpty && !Hls.Active)
            {
                if (video is not null)
                {
                    video.Dispose();
                    video = null;
                }

                continue;
            }

            var (pixels, width, height) = vlc.Take();
            var aspect = 0.0;
            if (pixels is null)
            {
                // No picture (nothing open, an audio CD, a disc still opening): black, so the browser has a
                // stream to show and reports it ready.
                (width, height, aspect) = (640, 480, 4.0 / 3);
                pixels = black ??= Black(width, height);
            }

            // The aspect can arrive after the first pictures: look again now and then.
            if (reshape || ++tick % tuning.Fps == 0 || video is null || keyframeWanted || video.Tuning != tuning)
            {
                reshape = false;
                if (aspect == 0)
                {
                    aspect = vlc.DisplayAspect();
                }

                var (outWidth, outHeight) = OutputSize(width, height, aspect, Screen.Height);
                if (keyframeWanted || video is null || video.Width != width || video.Height != height
                    || video.OutWidth != outWidth || video.OutHeight != outHeight || video.Tuning != tuning)
                {
                    keyframeWanted = false;
                    video?.Dispose();
                    video = new VideoEncoder(tuning, width, height, outWidth, outHeight);
                    video.AccessUnit += Send;
                }
            }

            video!.Write(pixels);
        }
    }

    void Send(byte[] unit)
    {
        var duration = (uint)(90000 / settings.Tuning.Fps);
        foreach (var pc in viewers.Keys)
        {
            if (pc.connectionState == RTCPeerConnectionState.connected)
            {
                pc.SendVideo(duration, unit);
            }
        }

        Hls.WriteVideo(unit);
    }

    static byte[] Black(int width, int height)
    {
        var data = new byte[width * height * 4];
        for (var i = 3; i < data.Length; i += 4)
        {
            data[i] = 255;
        }

        return data;
    }

    // Square pixels at the display aspect, at the stored height (no taller than the screen the catalog set):
    // 720x480 16:9 -> 854x480, 4:3 -> 640x480; 1920x1080 on a 1280x720 screen -> 1280x720.
    static (int Width, int Height) OutputSize(int width, int height, double aspect, int maxHeight)
    {
        if (aspect <= 0.5 || aspect > 4)
        {
            aspect = (double)width / height;
            if (height is 480 or 576 && width is 720 or 704)
            {
                aspect = 4.0 / 3; // a DVD whose aspect is not known yet
            }
        }

        var outHeight = maxHeight > 0 ? Math.Min(height, maxHeight) : height;
        outHeight -= outHeight % 2;
        var outWidth = (int)Math.Round(outHeight * aspect / 2) * 2;
        return (outWidth, outHeight);
    }

    /// <summary>
    /// Answers a browser's offer. hosts are the addresses the browser may reach this server at: each becomes a
    /// host candidate on the viewer's UDP port (the container's own addresses mean nothing to the browser).
    /// </summary>
    public async Task<string> Answer(string offerSdp, IEnumerable<string> hosts)
    {
        var port = TakePort();
        var pc = new RTCPeerConnection(new RTCConfiguration(), bindPort: port);
        pc.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 96, 90000, "packetization-mode=1;profile-level-id=42e01f;level-asymmetry-allowed=1"), MediaStreamStatusEnum.SendOnly));
        pc.addTrack(new MediaStreamTrack(new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2, "minptime=10;useinbandfec=1"), MediaStreamStatusEnum.SendOnly));
        pc.onconnectionstatechange += state =>
        {
            Log.Write($"viewer on port {port}: {state} ({viewers.Count} watching)");
            if (state == RTCPeerConnectionState.connected)
            {
                keyframeWanted = true; // a new encoder starts with a keyframe: the picture shows at once
            }
            else if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
            {
                if (viewers.TryRemove(pc, out _))
                {
                    pc.close();
                }
            }
        };
        pc.ondatachannel += channel =>
        {
            channel.onmessage += (_, _, data) => Key?.Invoke(Encoding.UTF8.GetString(data));
        };

        var result = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offerSdp });
        if (result != SetDescriptionResultEnum.OK)
        {
            pc.close();
            throw new InvalidOperationException("offer refused: " + result);
        }

        var answer = pc.createAnswer();
        await pc.setLocalDescription(answer);
        viewers[pc] = port;

        // Nobody connected within 20 s: the browser went away during the handshake.
        _ = Task.Delay(20000).ContinueWith(_ =>
        {
            if (pc.connectionState != RTCPeerConnectionState.connected && viewers.TryRemove(pc, out var _))
            {
                pc.close();
            }
        });
        return Candidates(answer.sdp, hosts, port);
    }

    int TakePort()
    {
        lock (portGate)
        {
            // SIPSorcery binds RTP to an even port only.
            var first = settings.RtcPortFirst + settings.RtcPortFirst % 2;
            var used = viewers.Values.ToHashSet();
            for (var i = 0; i <= settings.RtcPortLast - first; i += 2)
            {
                var port = Math.Max(nextPort + nextPort % 2, first);
                nextPort = port + 2 > settings.RtcPortLast ? first : port + 2;
                if (!used.Contains(port))
                {
                    return port;
                }
            }

            throw new InvalidOperationException("every port of RTC_PORTS is taken");
        }
    }

    static string Candidates(string sdp, IEnumerable<string> hosts, int port)
    {
        var list = hosts.Distinct().ToList();
        var result = new List<string>();
        foreach (var line in sdp.Split("\r\n"))
        {
            if (line.StartsWith("a=candidate:") || line == "a=end-of-candidates")
            {
                continue;
            }

            result.Add(line.StartsWith("c=IN IP4 ") && list.Count > 0 ? "c=IN IP4 " + list[0] : line);
            if (line.StartsWith("a=mid:"))
            {
                for (var i = 0; i < list.Count; i++)
                {
                    result.Add($"a=candidate:{i + 1} 1 udp {2130706431 - i} {list[i]} {port} typ host");
                }

                result.Add("a=end-of-candidates");
            }
        }

        return string.Join("\r\n", result);
    }
}
