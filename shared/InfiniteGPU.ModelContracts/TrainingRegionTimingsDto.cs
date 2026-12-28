using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>FP32 measurements of independent, stateless training regions. Never applies to an optimizer or a checkpoint.</summary>
public sealed record TrainingRegionTimingsDto(OnnxTimingsDto? Forward, OnnxTimingsDto? Backward)
{
    [JsonIgnore]
    public bool Valid => (Forward != null || Backward != null) &&
        Qualified(Forward) && Qualified(Backward);

    public bool Covers(string phase, string device, Fp32Workload work)
    {
        if (!Valid || work == default || !work.Fits(long.MaxValue)) return false;
        var samples = phase switch { "forward" => Forward, "backward" => Backward, _ => null };
        if (samples == null) return false;
        var target = device switch { "cpu" => samples.Cpu, "gpu" => samples.Gpu, "npu" => samples.Npu, _ => null };
        if (target == null) return false;
        foreach (var sample in target)
        {
            long cost = work[sample.Operation];
            if (cost != 0) work = work.Add(sample.Operation, -cost);
        }
        return work == default;
    }

    private static bool Qualified(OnnxTimingsDto? samples) =>
        samples == null || samples.Valid && Complete(samples.Cpu, samples.Cpu) &&
            Complete(samples.Gpu, samples.Cpu) && Complete(samples.Npu, samples.Cpu);

    private static bool Complete(KernelTiming[] target, KernelTiming[] baseline)
    {
        foreach (var sample in target)
        {
            if (sample.SmallRun == 0 || sample.LargeRun == 0) return false;
            bool matched = false;
            foreach (var cpu in baseline)
                if (cpu.Operation == sample.Operation && cpu.SmallWork == sample.SmallWork &&
                    cpu.LargeWork == sample.LargeWork) { matched = true; break; }
            if (!matched) return false;
        }
        return true;
    }
}
