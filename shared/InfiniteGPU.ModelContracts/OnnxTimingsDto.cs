using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Arithmetic by family, derived from resolved dimensions. No names, shapes, or tensor values.</summary>
public readonly record struct Fp32Workload(long MatMul, long Gemm, long Conv, long ConvTranspose, long Attention)
{
    public long this[string operation] => operation switch
    {
        "MatMul" => MatMul, "Gemm" => Gemm, "Conv" => Conv, "ConvTranspose" => ConvTranspose,
        "Attention" => Attention, _ => 0
    };

    public Fp32Workload Add(string operation, long work) => operation switch
    {
        "MatMul" => this with { MatMul = checked(MatMul + work) },
        "Gemm" => this with { Gemm = checked(Gemm + work) },
        "Conv" => this with { Conv = checked(Conv + work) },
        "ConvTranspose" => this with { ConvTranspose = checked(ConvTranspose + work) },
        "Attention" => this with { Attention = checked(Attention + work) },
        _ => this
    };

    // Work is advisory. It must fit the independently bounded total, including on overflow.
    public bool Fits(long total) =>
        MatMul >= 0 && Gemm >= 0 && Conv >= 0 && ConvTranspose >= 0 && Attention >= 0 &&
        (decimal)MatMul + Gemm + Conv + ConvTranspose + Attention <= total;
}

/// <summary>Serial FP32 probes. Durable permission, resource admission and billing never depend on these timings.</summary>
public sealed record OnnxTimingsDto(KernelTiming[] Cpu, KernelTiming[] Gpu, KernelTiming[] Npu)
{
    public const int MaximumFamilies = 5;

    [JsonIgnore]
    public bool Valid => Cpu is { Length: > 0 } && ValidTarget(Cpu) && ValidTarget(Gpu) && ValidTarget(Npu);

    private static bool ValidTarget(KernelTiming[]? target)
    {
        if (target == null || target.Length > MaximumFamilies) return false;
        for (int i = 0; i < target.Length; i++)
        {
            if (!target[i].Valid) return false;
            for (int j = 0; j < i; ++j)
                if (target[j].Operation == target[i].Operation) return false;
        }
        return true;
    }
}

/// <summary>Elapsed times in 100 ns ticks. A zero run means that sample never passed numerical and placement checks.</summary>
public readonly record struct KernelTiming(string Operation, long SmallWork, long LargeWork, long SmallRun,
    long LargeRun, long Setup, long Dispatch, double CopyPerByte)
{
    private const long MaximumTicks = TimeSpan.TicksPerMinute;

    // Keep the worker's estimate and the server's admission decision on the same measurement.
    // A small success cannot cover a larger accelerator workload after a failed second probe.
    public (long Work, long Run) Sample(long work, bool accelerator)
    {
        bool small = PreferSmall(work, SmallWork, LargeWork, accelerator && LargeRun == 0);
        return small ? (SmallWork, SmallRun) : (LargeWork, LargeRun);
    }

    public static bool PreferSmall(long work, long smallWork, long largeWork, bool smallOnly) =>
        smallOnly ? work <= smallWork : work <= Math.Sqrt((double)smallWork * largeWork);

    [JsonIgnore]
    public bool Valid => Operation is "MatMul" or "Gemm" or "Conv" or "ConvTranspose" or "Attention" &&
        SmallWork > 0 && LargeWork > SmallWork && SmallRun is >= 0 and <= MaximumTicks &&
        LargeRun is >= 0 and <= MaximumTicks && Setup is >= 0 and <= MaximumTicks &&
        Dispatch is >= 0 and <= MaximumTicks && CopyPerByte is >= 0 and <= MaximumTicks &&
        (SmallRun == 0 || SmallRun > Dispatch) && (LargeRun == 0 || LargeRun > Dispatch);
}
