using System.Diagnostics;

namespace StreamIso.Player;

/// <summary>
/// Turns the sound libVLC hands over into a steady 20 ms frame of 48 kHz stereo, silence when there is nothing.
/// The HLS muxer needs a stream that never stops; WebRTC is happy with it too. The volume of the rc "volume"
/// command is applied here.
///
/// libVLC hands sound over in bursts, some 300-400 ms before it is due, each block with the time it is due on
/// libVLC's clock; it shows each picture at its own time. Each sample goes out at its time, plus
/// <see cref="Delay"/>: the time a picture takes from libVLC to the viewers (the frame pump and the encoder),
/// so picture and sound leave together.
/// </summary>
sealed class AudioClock
{
    public const int FrameSamples = 960;    // 20 ms at 48 kHz, per channel
    const int Rate = 48000;
    const long FrameUs = 20_000;
    const long LateUs = 60_000;             // sound later than this is skipped, to catch up with the picture
    const long MaxQueuedUs = 2_000_000;     // more than libVLC ever hands over ahead

    /// <summary>
    /// How long after its time a sample goes out, in microseconds: a picture waits half a frame on average for the
    /// pump, and x264 took 40-60 ms per picture in testing.
    /// </summary>
    public const long Delay = 70_000;

    sealed class Block(short[] data, long due)
    {
        public readonly short[] Data = data;
        public int Offset;        // the next sample (interleaved index)
        public long Due = due;    // when Data[Offset] is due, on libVLC's clock

        public int Left => Data.Length - Offset;
    }

    readonly Queue<Block> queue = new();
    readonly object gate = new();
    long queued;                // samples (interleaved) in the queue
    long pausedAt = -1;

    /// <summary>rc scale: 256 is 100 %, 512 the most.</summary>
    public int Volume { get; set; } = 256;

    /// <summary>Called every 20 ms with one frame (interleaved stereo).</summary>
    public event Action<short[]>? Frame;

    /// <summary>Sound from libVLC, with the time its first sample is due on libVLC's clock.</summary>
    public void Write(short[] pcm, long due)
    {
        if (pcm.Length == 0)
        {
            return;
        }

        lock (gate)
        {
            queue.Enqueue(new Block(pcm, due));
            queued += pcm.Length;
            while (queued > MaxQueuedUs * Rate * 2 / 1_000_000 && queue.Count > 1)
            {
                queued -= queue.Dequeue().Left;
            }
        }
    }

    /// <summary>Drops what is waiting (a new disc, a seek).</summary>
    public void Flush()
    {
        lock (gate)
        {
            queue.Clear();
            queued = 0;
            pausedAt = -1;
        }
    }

    /// <summary>libVLC paused: what is waiting stays, and is due later by the time the pause lasts.</summary>
    public void Pause()
    {
        lock (gate)
        {
            if (pausedAt < 0)
            {
                pausedAt = Vlc.Clock();
            }
        }
    }

    public void Resume()
    {
        lock (gate)
        {
            if (pausedAt >= 0)
            {
                var shift = Vlc.Clock() - pausedAt;
                foreach (var block in queue)
                {
                    block.Due += shift;
                }

                pausedAt = -1;
            }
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
                if (pausedAt < 0)
                {
                    Fill(frame, Vlc.Clock() - Delay);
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

    // One frame of the sound due now; silence where there is none yet. The samples run on from block to block, so
    // the sound stays whole while it keeps to its time (within one frame early, LateUs late).
    void Fill(short[] frame, long now)
    {
        // Too late (the queue ran dry, or the sound came late): skip to what is due now.
        while (queue.Count > 0)
        {
            var head = queue.Peek();
            var late = now - head.Due;
            if (late <= LateUs)
            {
                break;
            }

            var skip = (int)Math.Min(head.Left, late * Rate / 1_000_000 * 2);
            skip -= skip % 2;
            if (skip >= head.Left)
            {
                queued -= head.Left;
                queue.Dequeue();
                continue;
            }

            Advance(head, skip);
            break;
        }

        if (queue.Count == 0 || queue.Peek().Due > now + FrameUs)
        {
            return; // not due yet: silence
        }

        var at = 0;
        while (at < frame.Length && queue.Count > 0)
        {
            var head = queue.Peek();
            var take = Math.Min(head.Left, frame.Length - at);
            Array.Copy(head.Data, head.Offset, frame, at, take);
            at += take;
            Advance(head, take);
            if (head.Left == 0)
            {
                queue.Dequeue();
            }
        }
    }

    void Advance(Block block, int samples)
    {
        block.Offset += samples;
        block.Due += samples * 1_000_000L / (Rate * 2);
        queued -= samples;
    }
}
