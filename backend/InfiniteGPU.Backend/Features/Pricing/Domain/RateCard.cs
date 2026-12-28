using System.Globalization;
using System.Text.Json;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Backend.Features.Pricing.Domain;

/// <summary>Local USD schedule. Updating a setting applies only to subsequent admissions.</summary>
public sealed class RateCard
{
    internal const long StandardMemoryPerItem = 8L << 30;

    public string Version { get; set; } = "2026-12";
    public decimal CustomerFactor { get; set; } = .75m;
    public decimal GlobalMultiplier { get; set; } = 1m;
    public decimal CpuMultiplier { get; set; } = 1m;
    public decimal GpuMultiplier { get; set; } = 1m;
    public decimal NpuMultiplier { get; set; } = 1m;
    public decimal RamMultiplier { get; set; } = 1m;
    public decimal VideoMemoryMultiplier { get; set; } = 1m;
    public decimal TrainingMultiplier { get; set; } = 1m;
    public decimal InferenceMultiplier { get; set; } = 1m;
    public decimal InputMultiplier { get; set; } = 1m;
    public decimal OutputMultiplier { get; set; } = 1m;
    public decimal CpuHourly { get; set; } = .134m;
    public decimal GpuHourly { get; set; } = .70m;
    public decimal CpuSecondsPerItem { get; set; } = 3m;
    public decimal GpuSecondsPerItem { get; set; } = 1.2m;
    public decimal InputPerMillion { get; set; } = .057m;
    public decimal OutputPerMillion { get; set; } = .339m;
    public decimal PromptTokensPerSecond { get; set; } = 500m;
    public decimal GeneratedTokensPerSecond { get; set; } = 25m;
    public decimal TrainingSecondsPerStep { get; set; } = 3m;

    public bool Valid() => !string.IsNullOrWhiteSpace(Version) && Version.Length <= 48 &&
        CustomerFactor is > 0 and < 1 &&
        new[] { GlobalMultiplier, CpuMultiplier, GpuMultiplier, NpuMultiplier, RamMultiplier, VideoMemoryMultiplier,
            TrainingMultiplier, InferenceMultiplier, InputMultiplier, OutputMultiplier }.All(x => x is >= .01m and <= 10m) &&
        new[] { CpuHourly, GpuHourly, CpuSecondsPerItem, GpuSecondsPerItem, InputPerMillion, OutputPerMillion,
            PromptTokensPerSecond, GeneratedTokensPerSecond, TrainingSecondsPerStep }.All(x => x is >= .0001m and <= 100000m);

    public FrozenPrice Compute(int units, long ram, long video, bool gpu, bool npu, bool training = false,
        string trainingSource = "onnx")
    {
        if (units < 1 || units > 10_000_000) throw new ArgumentOutOfRangeException(nameof(units));
        if (training && (video != 0 || !TrainingBilling.AllowsStep(
            npu ? Processor.Npu : gpu ? Processor.Gpu : Processor.Cpu, trainingSource)))
            throw new NotSupportedException("No verified training step price exists for this processor.");
        // A batch reserves one memory envelope per independent example. Repeating the same
        // request in a batch must not switch a small CPU workload to a high-memory profile.
        // Training steps reuse the same allocation.
        var highMemory = ram > StandardMemoryPerItem * (training ? 1 : units);
        var profile = npu ? "unified" : gpu ? "gpu" :
            highMemory ? "memory" : "cpu";
        var seconds = training ? TrainingSecondsPerStep : gpu || npu ? GpuSecondsPerItem : CpuSecondsPerItem;
        var unit = (gpu || npu ? GpuHourly : CpuHourly) * seconds;
        return new FrozenPrice(Snapshot(), profile, training ? "step" : "item", units, 0,
            Math.Max(1, ram), Math.Max(0, video), unit, 0, seconds, 0)
        {
            TrainingSource = training ? trainingSource : null
        };
    }

    public FrozenPrice Tokens(int prompt, int generated, long ram, bool cpuOnly = false)
    {
        if (prompt is < 1 or > 100_000_000 || generated is < 1 or > 100_000_000)
            throw new ArgumentException("Invalid token limits.");
        return new FrozenPrice(Snapshot(), cpuOnly ? "decoder-cpu" : "decoder-hybrid", "token", prompt, generated,
            Math.Max(1, ram), cpuOnly ? 0 : Math.Max(1, ram),
            InputPerMillion * InputMultiplier / 1_000_000, OutputPerMillion * OutputMultiplier / 1_000_000,
            1 / PromptTokensPerSecond, 1 / GeneratedTokensPerSecond);
    }

    // The configuration binder owns this instance. Quotes retain a copy of the value-type rates
    // and immutable version string, including during a subsequent configuration refresh.
    private RateCard Snapshot() => (RateCard)MemberwiseClone();
}

public sealed record FrozenPrice(RateCard Rates, string Profile, string Unit, int Limit, int OutputLimit,
    long RamBytes, long VideoBytes, decimal InputRate, decimal OutputRate, decimal InputTime, decimal OutputTime)
{
    // A training price is bound to the engine family from quote through settlement.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TrainingSource { get; init; }

    // Only the session ceiling carries this flag. Each physical task stores its concrete price.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int RegionVersion { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrainingPhases { get; init; }

    // Bound only to the physical, immutable calculation of one phase. A session
    // ceiling or a regular inference quote cannot settle a training region.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal string? RegionPhase { get; init; }

    public static string Usd(decimal amount) => amount.ToString("0.############", CultureInfo.InvariantCulture);
    private decimal Base(int units, int outputs) => Rates.GlobalMultiplier * Rates.CustomerFactor *
        (Unit == "step" ? Rates.TrainingMultiplier : Rates.InferenceMultiplier) * (units * InputRate + outputs * OutputRate)
        / (Unit == "token" ? 1m : 3600m);

    internal (decimal Compute, decimal Ram, decimal Video) Components(bool fallbackToCpu = false)
    {
        if (Profile == "decoder-hybrid" && fallbackToCpu)
            return (.55m * Rates.CpuMultiplier, .10m * Rates.RamMultiplier, 0m);
        (decimal compute, decimal ram, decimal video) = Profile switch
        {
            "cpu" or "decoder-cpu" => (.80m, .20m, 0m), "memory" => (.65m, .35m, 0m), "unified" => (.75m, .25m, 0m),
            "decoder" or "decoder-hybrid" => (.55m, .10m, .35m),
            _ => (.70m, .10m, .20m)
        };
        return (compute * (Profile switch
        {
            "cpu" or "memory" or "decoder-cpu" => Rates.CpuMultiplier,
            "unified" => Rates.NpuMultiplier, _ => Rates.GpuMultiplier
        }), ram * Rates.RamMultiplier, video * Rates.VideoMemoryMultiplier);
    }

    // Reserve the more expensive of native execution and its CPU fallback. A BLAS or
    // DirectX selection can change between stages, even with one immutable quote.
    internal decimal MaximumFactor
    {
        get
        {
            var c = Components();
            var total = c.Compute + c.Ram + c.Video;
            if (Profile != "decoder-hybrid") return total;
            var cpu = Components(fallbackToCpu: true);
            return Math.Max(total, cpu.Compute + cpu.Ram);
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal Maximum
    {
        get
        {
            return Math.Ceiling(Base(Limit, OutputLimit) * MaximumFactor * 1_000_000_000_000m)
                / 1_000_000_000_000m;
        }
    }

    internal decimal Cost(int units, int outputs) => Base(units, outputs);
    internal decimal Seconds(int units, int outputs) => units * InputTime + outputs * OutputTime;
    public decimal ConservativeHourly => Math.Floor(Base(Limit, OutputLimit) *
        Math.Min(Components().Compute, Components(fallbackToCpu: true).Compute) * .8m * 3600m /
        Seconds(Limit, OutputLimit) * 1_000_000m) / 1_000_000m;

    public string Freeze() => JsonSerializer.Serialize(this);
    public static FrozenPrice Restore(string json) => JsonSerializer.Deserialize<FrozenPrice>(json)
        ?? throw new InvalidDataException("A valid accepted quote is required.");
}
