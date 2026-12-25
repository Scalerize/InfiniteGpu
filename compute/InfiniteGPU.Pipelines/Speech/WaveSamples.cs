using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Expand one requested source track or mix channels to mono, before resampling.</summary>
internal static class WaveSamples
{
    internal static void Decode(ReadOnlySpan<byte> data, Span<float> result, WaveHeader wave, int channel,
        bool mono, CancellationToken ct)
    {
        if (data.Length != (long)result.Length * wave.FrameBytes) throw new InvalidDataException("Partial audio frames.");
        if (wave is { Channels: 1, Encoding: WaveEncoding.Pcm, Bits: 16 })
        {
            var samples = MemoryMarshal.Cast<byte, short>(data);
            for (int i = 0; i < samples.Length; i++)
            {
                if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
                result[i] = samples[i] / 32768f;
            }
            return;
        }

        int mix = mono ? wave.Channels : 1;
        int stride = wave.Bits / 8;
        int first = channel * stride;
        for (int i = 0; i < result.Length; i++)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            var sample = data[(i * wave.FrameBytes + first)..];
            double sum = 0;
            for (int c = 0; c < mix; c++)
            {
                sum += (wave.Encoding, wave.Bits) switch
                {
                    (WaveEncoding.Pcm, 8) => (sample[0] - 128) / 128d,
                    (WaveEncoding.Pcm, 16) => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768d,
                    (WaveEncoding.Pcm, 24) => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) / 2147483648d,
                    (WaveEncoding.Pcm, 32) => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648d,
                    (WaveEncoding.Float, 32) => BinaryPrimitives.ReadSingleLittleEndian(sample),
                    (WaveEncoding.Float, 64) => BinaryPrimitives.ReadDoubleLittleEndian(sample),
                    (WaveEncoding.ALaw, 8) => ALaw(sample[0]) / 32768d,
                    (WaveEncoding.MuLaw, 8) => MuLaw(sample[0]) / 32768d,
                    _ => throw new InvalidDataException("Unsupported WAVE sample format.")
                };
                sample = sample[stride..];
            }
            result[i] = (float)(sum / mix);
            if (!float.IsFinite(result[i])) throw new InvalidDataException("Non-finite audio input.");
        }
    }

    // ITU-T G.711 reconstruction levels expressed in signed 16-bit PCM units.
    private static int ALaw(int octet)
    {
        int code = octet ^ 0x55;
        int segment = (code >> 4) & 7;
        int value = ((code & 15) << 4) + 8;
        if (segment > 0) value = (value + 256) << (segment - 1);
        return (code & 128) == 0 ? -value : value;
    }

    private static int MuLaw(int octet)
    {
        int code = octet ^ 0xff;
        int value = ((((code & 15) << 3) + 132) << ((code >> 4) & 7)) - 132;
        return (code & 128) == 0 ? value : -value;
    }
}
