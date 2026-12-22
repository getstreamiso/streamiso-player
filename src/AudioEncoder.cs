using Concentus;
using Concentus.Enums;

namespace StreamIso.Player;

/// <summary>Encodes 48 kHz stereo to Opus in 20 ms packets, the usual WebRTC audio.</summary>
sealed class AudioEncoder
{
    const int FrameSamples = 960; // 20 ms at 48 kHz, per channel
    readonly IOpusEncoder encoder;
    readonly short[] frame = new short[FrameSamples * 2];
    readonly byte[] packet = new byte[1500];
    int filled;

    /// <summary>Called with each Opus packet and its length in RTP units (samples per channel).</summary>
    public event Action<byte[], uint>? Packet;

    public AudioEncoder()
    {
        encoder = OpusCodecFactory.CreateEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = 128000;
    }

    public void Write(short[] interleaved)
    {
        var offset = 0;
        while (offset < interleaved.Length)
        {
            var take = Math.Min(frame.Length - filled, interleaved.Length - offset);
            Array.Copy(interleaved, offset, frame, filled, take);
            filled += take;
            offset += take;
            if (filled == frame.Length)
            {
                var length = encoder.Encode(frame, FrameSamples, packet, packet.Length);
                Packet?.Invoke(packet[..length], FrameSamples);
                filled = 0;
            }
        }
    }
}
