using System.Diagnostics;

namespace StreamIso.Player;

/// <summary>
/// Turns the sound libVLC hands over (in bursts, and none at all while paused or with no disc) into a steady
/// 20 ms frame of 48 kHz stereo, silence when there is nothing. The HLS muxer needs a stream that never stops;
/// WebRTC is happy with it too. The volume of the rc "volume" command is applied here.
/// </summary>
sealed class AudioClock
{
    public const int FrameSamples = 960; // 20 ms at 48 kHz, per channel
    const int Prebuffer = FrameSamples * 2 * 2;  // 40 ms waits before playing, to ride over the bursts
    const int Ceiling = FrameSamples * 2 * 15;   // 300 ms: more means the sound runs late; drop down to the floor

    readonly Queue<short> ring = new();
    readonly object gate = new();
    bool playing;

    /// <summary>rc scale: 256 is 100 %, 512 the most.</summary>
    public int Volume { get; set; } = 256;

    /// <summary>Called every 20 ms with one frame (interleaved stereo).</summary>
    public event Action<short[]>? Frame;

    public void Write(short[] pcm)
    {
        lock (gate)
        {
            foreach (var s in pcm)
            {
                ring.Enqueue(s);
            }

            while (ring.Count > Ceiling)
            {
                for (var i = 0; i < FrameSamples * 2 * 10 && ring.Count > 0; i++)
                {
                    ring.Dequeue();
                }
            }
        }
    }

    /// <summary>Drops what is waiting (a new disc, a seek).</summary>
    public void Flush()
    {
        lock (gate)
        {
            ring.Clear();
            playing = false;
        }
    }

    public void Start(CancellationToken stop)
    {
        new Thread(() => Run(stop)) { IsBackground = true, Name = "audio-clock", Priority = ThreadPriority.AboveNormal }.Start();
    }

    void Run(CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        var period = TimeSpan.FromMilliseconds(20);
        var next = clock.Elapsed;
        while (!stop.IsCancellationRequested)
        {
            next += period;
            var wait = next - clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                Thread.Sleep(wait);
            }
            else if (wait < -period * 10)
            {
                next = clock.Elapsed;
            }

            var frame = new short[FrameSamples * 2];
            lock (gate)
            {
                if (!playing && ring.Count >= Prebuffer)
                {
                    playing = true;
                }

                if (playing && ring.Count >= frame.Length)
                {
                    for (var i = 0; i < frame.Length; i++)
                    {
                        frame[i] = ring.Dequeue();
                    }
                }
                else
                {
                    playing = false; // ran dry: wait for the prebuffer again
                }
            }

            var volume = Volume;
            if (volume != 256)
            {
                for (var i = 0; i < frame.Length; i++)
                {
                    frame[i] = (short)Math.Clamp(frame[i] * volume / 256, short.MinValue, short.MaxValue);
                }
            }

            Frame?.Invoke(frame);
        }
    }
}
