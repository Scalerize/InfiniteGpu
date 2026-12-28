namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>Device.ComputeTops describes the primary provider only. A slower CPU cannot
/// borrow its rate. All active minima already use the same conservative accounting pool.</summary>
internal readonly record struct ComputeRates(double Cpu, double Gpu, double Npu)
{
    internal static ComputeRates Remaining(HardwareCapabilitiesDto? hardware, double used,
        string? primary, double remaining)
    {
        if (hardware == null)
        {
            // A SQL-only snapshot cannot establish a second processor.
            var rate = Math.Max(0, remaining);
            return primary switch
            {
                "gpu" => new(0, rate, 0),
                "npu" => new(0, 0, rate),
                _ => new(rate, 0, 0)
            };
        }

        bool allowed = hardware.Engines is { AcceleratorsAllowed: true };
        return new(Free(hardware.CpuEstimatedTops),
            allowed && hardware.Engines!.GpuVerified ? Free(hardware.GpuEstimatedTops) : 0,
            allowed && hardware.NpuVerified ? Free(hardware.NpuEstimatedTops) : 0);

        double Free(double? rate) => Math.Max(0, (rate ?? 0) - used);
    }

    internal double For(string? chip) => chip switch { "gpu" => Gpu, "npu" => Npu, _ => Cpu };
}
