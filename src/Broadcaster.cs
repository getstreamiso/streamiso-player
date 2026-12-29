using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace StreamIso.Player;

/// <summary>
/// The picture and sound the browsers get:
///
///   libVLC ─┬─ pictures ─ (as shown, the last one repeated on still menus) ─── ffmpeg/x264 ─ H.264 ─┬─ WebRTC viewers
///           │                                                                                    └─ HLS (on demand)
///           └─ sound ─ AudioClock (steady 20 ms) ─┬─ Opus ─ WebRTC viewers
///                                                 └─ PCM ─ HLS
///
/// Each viewer has its own peer connection on one UDP port of RTC_PORTS, and a data channel for the remote.
/// There is one for each session; the sessions share the ports, and the encoder's threads (see <see cref="Share"/>).
/// </summary>
sealed class Broadcaster
{
    readonly Settings settings;
    readonly Vlc vlc;
    readonly AudioEncoder opus = new();
    readonly ConcurrentDictionary<RTCPeerConnection, int> viewers = new();
    readonly ConcurrentDictionary<RTCPeerConnection, double> losses = new(); // each viewer's last share lost
    readonly Adapt adapt = new();
    int sendingFps; // the pictures a second the encoder was started for
    int sendingRate, fullRate; // kbit/s: what the encoder sends now, and what it would with no network limit
    readonly RtcPorts ports;
    readonly Func<int> playing;
    VideoEncoder? video;
    volatile bool reshape = true;
    volatile bool keyframeWanted;
    readonly KeyframeRequests requests = new();

    /// <summary>Keys from a viewer's data channel ("up", "down", "left", "right", "ok").</summary>
    public event Action<string>? Key;

    public Hls Hls { get; }

    /// <summary>The largest picture sent; the catalog sets it (POST /api/room/screen).</summary>
    public (int Width, int Height) Screen { get; set; }

    /// <summary>playing: how many sessions have a disc open now.</summary>
    public Broadcaster(Settings settings, Vlc vlc, AudioClock audio, RtcPorts ports, Func<int> playing)
    {
        this.settings = settings;
        this.vlc = vlc;
        this.ports = ports;
        this.playing = playing;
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
                    try
                    {
                        pc.SendAudio(duration, packet);
                    }
                    catch (Exception e)
                    {
                        NotSent("sound", e); // one leaving now; the others go on
                    }
                }
            }
        };
    }

    /// <summary>The session it streams ("1", "2"...).</summary>
    public string Session => settings.Session;

    public int ViewerCount => viewers.Count;

    /// <summary>The most pictures a second this session sends.</summary>
    public int Fps => settings.Tuning.MostFps;

    public void Start(CancellationToken stop)
    {
        new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    Pump(stop);
                }
                catch (Exception e)
                {
                    // an error here would end the player, with every session: this one starts over
                    Log.Write("video: " + e);
                    video?.Dispose();
                    video = null;
                    Thread.Sleep(1000);
                }
            }
        }) { IsBackground = true, Name = "frame-pump" }.Start();
    }

    // Someone needs a keyframe: from a new encoder, or, with others watching, the next one of this encoder.
    void WantKeyframe()
    {
        var connected = viewers.Keys.Count(v => v.connectionState == RTCPeerConnectionState.connected);
        if (!KeyframeRequests.CanWait(connected, settings.Tuning.KeyInterval, Volatile.Read(ref sendingFps)))
        {
            keyframeWanted = true;
        }
    }

    // Without a new picture for this long, the last one is repeated: a still menu, a pause.
    static readonly TimeSpan Still = TimeSpan.FromMilliseconds(100);

    // The pictures a second taken for a disc that does not tell its own, and the most a still one is repeated at.
    const int UsualFps = 30;

    // Feeds the encoder with each picture as libVLC shows it, so a film keeps its own pace: at a fixed 30 a second,
    // one in four of a film's 24 was sent twice, and it moved in jerks. No more than the settings' pictures a second,
    // when they set a limit, and on a still menu the last one again. The encoder is replaced when the picture's size, display
    // aspect or rate changes. With nobody watching, nothing is encoded.
    void Pump(CancellationToken stop)
    {
        var slot = TimeSpan.Zero; // when the settings' rate has room for the next picture
        var last = TimeSpan.Zero; // when the last one was sent
        var still = true;
        var looked = TimeSpan.Zero;
        var rate = UsualFps;
        var sent = 0;        // new pictures since the last look at the disc's rate
        var doubled = false; // a deinterlacer that makes a picture of each field: twice the disc's rate
        byte[]? black = null;
        while (!stop.IsCancellationRequested)
        {
            var full = Capped(Share(settings.Tuning, playing()), BitrateCap);
            var tuning = Capped(full, adapt.Cap);
            var gpu = Gpu.Use(tuning);
            var period = TimeSpan.FromSeconds(1.0 / tuning.MostFps);
            var wait = last + (still ? TimeSpan.FromSeconds(1.0 / Math.Min(rate, UsualFps)) : Still) - Vlc.Now;
            var fresh = vlc.WaitPicture(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
            if (fresh && Vlc.Now < slot - period * 0.4)
            {
                continue; // more pictures than the settings send; if it is the last one, it goes out as a still
            }

            still = !fresh;
            sent += fresh ? 1 : 0;
            last = Vlc.Now;
            // A picture late by up to half its time does not cost the next one its place.
            slot = (slot > last - period * 0.5 ? slot : last - period * 0.5) + period;

            if (viewers.IsEmpty && !Hls.Active)
            {
                if (video is not null)
                {
                    video.Dispose();
                    video = null;
                }

                restamp = true;
                continue;
            }

            var (pixels, width, height, at) = vlc.Take();
            var aspect = 0.0;
            if (pixels is null)
            {
                // No picture (nothing open, an audio CD, a disc still opening): black, so the browser has a
                // stream to show and reports it ready.
                (width, height, aspect) = (640, 480, 4.0 / 3);
                pixels = black ??= Black(width, height);
            }

            if (still)
            {
                at = last;
            }

            // The aspect can arrive after the first pictures: look again now and then.
            if (reshape || last - looked > TimeSpan.FromSeconds(1) || video is null || keyframeWanted || video.Tuning != tuning || video.Gpu != gpu)
            {
                var pace = last - looked > TimeSpan.FromSeconds(1) ? sent / (last - looked).TotalSeconds : 0;
                doubled &= !reshape;
                reshape = false;
                looked = last;
                sent = 0;
                rate = Math.Min(UsualFps, tuning.MostFps);
                if (aspect == 0)
                {
                    (aspect, var own) = vlc.Shape(width, height);
                    if (own >= 10)
                    {
                        doubled |= pace > own * 1.7;
                        rate = Math.Min((int)Math.Round(doubled ? own * 2 : own), tuning.MostFps);
                    }
                }

                var (outWidth, outHeight) = OutputSize(width, height, aspect, Screen.Height);
                if (keyframeWanted || video is null || video.Width != width || video.Height != height
                    || video.OutWidth != outWidth || video.OutHeight != outHeight || video.Rate != rate || video.Tuning != tuning || video.Gpu != gpu)
                {
                    keyframeWanted = false;
                    requests.Sent(Vlc.Now);
                    video?.Dispose();
                    video = new VideoEncoder(tuning, width, height, outWidth, outHeight, rate, gpu);
                    Volatile.Write(ref sendingRate, outHeight > 720 ? tuning.BlurayBitrate : tuning.Bitrate);
                    Volatile.Write(ref fullRate, outHeight > 720 ? full.BlurayBitrate : full.Bitrate);
                    Volatile.Write(ref sendingFps, rate);
                    video.AccessUnit += Send;
                }
            }

            if (!video!.Write(pixels, at) && video.Gpu && video.Stopped)
            {
                Gpu.Failed(); // the next picture starts an encoder on the CPU
            }
        }
    }

    long told = -NotSentEvery; // when NotSent last wrote
    const long NotSentEvery = 10_000;

    // A viewer that cannot take the stream at all (a browser without H.264) fails on every picture: one line says it,
    // not twenty-five a second.
    void NotSent(string what, Exception e)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref told);
        if (now - last >= NotSentEvery && Interlocked.CompareExchange(ref told, now, last) == last)
        {
            Log.Write($"viewer: the {what} was not sent: {e.Message}");
        }
    }

    TimeSpan stamped; // the time the next picture's RTP timestamp stands for
    volatile bool restamp = true; // nobody was watching: the timestamps start over

    // Each picture's RTP timestamp follows the time it was shown, whatever the pace (and through a new encoder,
    // which loses the last picture of the one before). A gap, however long, stays in them: the sound's go on
    // meanwhile, and the browser would play the picture that much out of step with it.
    void Send(byte[] unit, TimeSpan at, TimeSpan next)
    {
        if (restamp)
        {
            restamp = false;
            stamped = at;
        }

        var duration = (uint)Math.Max(1, Math.Round((next - stamped).TotalSeconds * 90000));
        stamped += TimeSpan.FromSeconds(duration / 90000.0);
        foreach (var pc in viewers.Keys)
        {
            if (pc.connectionState == RTCPeerConnectionState.connected)
            {
                try
                {
                    pc.SendVideo(duration, unit);
                }
                catch (Exception e)
                {
                    NotSent("picture", e); // one leaving now; the others go on
                }
            }
        }

        Hls.WriteVideo(unit);
    }

    /// <summary>
    /// The settings' encoder threads split between the sessions playing, at least one each: two discs at once
    /// encode with half the threads each, so neither takes the whole CPU. A disc opening or closing elsewhere
    /// starts the encoder again with its new share.
    /// </summary>
    public static Tuning Share(Tuning tuning, int playing) =>
        playing <= 1 ? tuning : tuning with { Threads = Math.Max(1, tuning.Threads / playing) };

    int bitrateCap;

    /// <summary>
    /// The most kbit/s this session sends (0: the settings' bit rates): the catalog sets it for the quality of
    /// whoever opened the disc. Changing it starts the encoder again.
    /// </summary>
    public int BitrateCap
    {
        get => Volatile.Read(ref bitrateCap);
        set => Volatile.Write(ref bitrateCap, Math.Max(0, value));
    }

    /// <summary>The most kbit/s the viewers' network takes now (0: no limit of its own).</summary>
    public int NetworkCap => adapt.Cap;

    /// <summary>The bit rates no higher than cap kbit/s (0: as they are).</summary>
    public static Tuning Capped(Tuning tuning, int cap) =>
        cap <= 0 ? tuning : tuning with { Bitrate = Math.Min(tuning.Bitrate, cap), BlurayBitrate = Math.Min(tuning.BlurayBitrate, cap) };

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
    /// keys: whether the viewer's data channel may send the remote's keys (see <see cref="ViewerTokens"/>).
    /// </summary>
    public async Task<string> Answer(string offerSdp, IEnumerable<string> hosts, bool keys)
    {
        var port = ports.Take();
        RTCPeerConnection? pc = null;
        try
        {
            pc = new RTCPeerConnection(new RTCConfiguration(), bindPort: port);
            return await Answer(pc, port, offerSdp, hosts, keys);
        }
        catch
        {
            // An offer it cannot answer: neither the connection nor its port stay taken. (It is not among the viewers
            // yet, whose port goes back when they leave.)
            pc?.close();
            ports.Release(port);
            throw;
        }
    }

    async Task<string> Answer(RTCPeerConnection pc, int port, string offerSdp, IEnumerable<string> hosts, bool keys)
    {
        pc.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 96, 90000, "packetization-mode=1;profile-level-id=42e01f;level-asymmetry-allowed=1"), MediaStreamStatusEnum.SendOnly));
        pc.addTrack(new MediaStreamTrack(new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2, "minptime=10;useinbandfec=1"), MediaStreamStatusEnum.SendOnly));
        pc.onconnectionstatechange += state =>
        {
            Log.Write($"viewer on port {port}: {state} ({viewers.Count} watching)");
            if (state == RTCPeerConnectionState.connected)
            {
                WantKeyframe(); // a new encoder starts with a keyframe: the picture shows at once
            }
            else if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
            {
                if (viewers.TryRemove(pc, out _))
                {
                    pc.close();
                    ports.Release(port);
                }

                losses.TryRemove(pc, out _);
                if (viewers.IsEmpty)
                {
                    adapt.Reset();
                }
            }
        };
        pc.OnReceiveReport += (_, _, report) =>
        {
            // The browser cannot go on without a whole picture: packets lost, or its decoder started over (a Samsung TV's
            // does, half a second after the first picture, and shows black until it gets one).
            if (report.FeedbackMessages.Any(f => f.Header.PacketType == RTCPReportTypesEnum.PSFB
                    && f.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
                && requests.Take(Vlc.Now))
            {
                WantKeyframe();
            }

            // the browser's receiver report: the share of the video's packets lost since its last one (only the
            // video's: the sound's reports come here too)
            var samples = report.ReceiverReport?.ReceptionReports?.Where(s => s.SSRC == pc.VideoLocalTrack.Ssrc).ToList();
            if (samples is not { Count: > 0 })
            {
                return;
            }

            if (!viewers.ContainsKey(pc))
            {
                return; // one that left: its last loss would hold the bit rate down for the others
            }

            losses[pc] = samples.Max(s => s.FractionLost) / 256.0;
            var worst = losses.Values.DefaultIfEmpty(0).Max();
            var rate = Volatile.Read(ref sendingRate);
            if (rate > 0 && adapt.Report(worst, rate, Volatile.Read(ref fullRate), DateTime.UtcNow) is { } cap)
            {
                Log.Write(cap > 0
                    ? $"network: {worst:P0} of the packets lost, bit rate down to {cap} kbit/s"
                    : "network: clean again, bit rate back to the settings'");
            }
        };
        if (keys)
        {
            pc.ondatachannel += channel =>
            {
                channel.onmessage += (_, _, data) => Key?.Invoke(Encoding.UTF8.GetString(data));
            };
        }

        var result = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offerSdp });
        if (result != SetDescriptionResultEnum.OK)
        {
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
                ports.Release(port);
            }
        });
        return Candidates(answer.sdp, hosts, port);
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
