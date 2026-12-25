using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Speech;

internal static class PassageAssembly
{
    internal static PipelineReply Join(string directory, PipelineActivation[] parts, PipelineRuntimeLimits limits, CancellationToken ct)
    {
        if (parts.Length == 0) throw new InvalidDataException("Missing speech passages.");
        long total = parts.Sum(p => checked(p.Bytes - PcmWave.HeaderSize));
        if (total <= 0 || total + PcmWave.HeaderSize > (long)limits.MaxOutputMiB << 20)
            throw new InvalidDataException("Assembled audio exceeds the configured output size.");
        using var output = new FileStream(Path.Combine(directory, "result.bin"), FileMode.CreateNew, FileAccess.Write);
        Span<byte> header = stackalloc byte[PcmWave.HeaderSize];
        int rate = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var input = File.OpenRead(Path.Combine(directory, $"input.{i}.wav"));
            if (input.Length != parts[i].Bytes) throw new InvalidDataException("Incorrect passage size.");
            input.ReadExactly(header);
            int current = PcmWave.ReadRate(header, input.Length);
            if (i == 0)
            {
                rate = current;
                if (rate < limits.MinSampleRateHz || rate > limits.MaxSampleRateHz ||
                    total > 2L * rate * limits.MaxAudioOutputSeconds)
                    throw new InvalidDataException("Assembled audio exceeds server policy.");
                PcmWave.WriteHeader(header, rate, checked((int)total));
                output.Write(header);
            }
            if (current != rate) throw new InvalidDataException("Incompatible sample rates.");
            input.CopyTo(output);
        }
        return new(Format: "wav");
    }
}
