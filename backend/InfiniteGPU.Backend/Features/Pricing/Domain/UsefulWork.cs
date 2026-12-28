namespace InfiniteGPU.Backend.Features.Pricing.Domain;

/// <summary>Lease-checked process counters. An absent counter is worth zero, never the hardware capacity.</summary>
internal sealed record Meter(string Engine, decimal ActiveSeconds, long RamBytes, long VideoBytes,
    bool Shared, int Input = 0, int Output = 0, decimal Effort = 1, string Phase = "inference")
{
    // Recorded only after the server validates the portable lease. This is evidence,
    // not a price component. Historical meters omit it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PortableProfile { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RegionPhase { get; init; }

    // Set only after the lease-bound files have been verified in storage.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool VerifiedRegionOutputs { get; init; }

    public static Meter Capture(ExecutionMetricsDto value, string engine, long ram, long video, bool cooperative,
        string phase, decimal effort)
    {
        // A compiler or reducer can omit the legacy GiB field. Cooperative jobs report
        // assigned weights there and the live working set separately.
        var mismatch = !cooperative && value.MemoryGBytes > 0 && value.WorkingBytes > 0 &&
            Math.Abs(value.MemoryGBytes - value.WorkingBytes / 1073741824d) > 0.000001d;
        var invalidRam = mismatch || value.WorkingBytes < 0 || value.WorkingBytes > ram;
        var invalidVideo = (cooperative || engine != "cpu") &&
            (value.AcceleratorBytes < 0 || value.AcceleratorBytes > video);
        // All workers send TimeSpan.TotalSeconds as a double. Validate the original counters,
        // then recover 100 ns ticks before comparing with the decimal time in the accepted quote.
        decimal active = !invalidRam && !invalidVideo && value.ComputeSeconds is > 0 and <= 604800 &&
            value.ComputeSeconds <= value.DurationSeconds ? decimal.Round((decimal)value.ComputeSeconds, 7) : 0;
        var memory = invalidRam ? 0 : value.WorkingBytes;
        var vram = !invalidVideo && (cooperative || engine != "cpu") ? value.AcceleratorBytes : 0;
        var tokens = cooperative || phase is "pipeline" or "pipeline-stage";
        return new Meter(engine, active, memory, vram, engine == "npu",
            tokens ? value.InputUnits : 0, tokens ? value.OutputUnits : 0, effort, phase);
    }
}

internal sealed record Contribution(Guid SubtaskId, Meter Meter, bool OwnDevice = false);
internal sealed record Line(Guid SubtaskId, string Engine, string Phase, decimal Weight, decimal NormalizedSeconds,
    decimal ActiveSeconds, decimal Speed, decimal RamFraction, decimal VideoFraction, decimal Factor,
    decimal ProviderShare, decimal Debit, decimal Credit);

/// <summary>Allocation on one accepted task. Waiting, transfers, retries and the number of devices are never units.</summary>
internal static class UsefulWork
{
    private const decimal Scale = 1_000_000_000_000m;
    private static decimal Floor(decimal value) => decimal.Floor(value * Scale) / Scale;
    private static decimal Fraction(decimal value, decimal envelope) =>
        envelope <= 0 ? 0 : Math.Clamp(value / envelope, 0, 1);

    // Independent pipeline examples report their own tokens. Cooperative stages share one
    // sequence and use layer counts instead. Only the accepted quote sets the reference speed.
    private static decimal Effort(FrozenPrice price, Meter meter) =>
        price.Unit == "token" && meter.Phase == "pipeline"
            ? price.Seconds(meter.Input, meter.Output)
            : meter.Effort;

    internal static Line[] Settle(FrozenPrice price, IReadOnlyList<Contribution> participants)
    {
        if (participants.Count == 0 || price.RegionPhase != null && participants.Count != 1 ||
            participants.Any(p => p.Meter.Effort <= 0) ||
            participants.Select(p => p.SubtaskId).Distinct().Count() != participants.Count)
            throw new InvalidDataException("A single accepted contribution per subtask is required.");
        // One LoRA leader reports the validated updates, irrespective of how many PCs executed layers.
        // For ONNX, admission has already determined the exact number of global reference steps.
        var inputs = price.Unit == "token" || price.TrainingSource == "language"
            ? participants.Sum(p => p.Meter.Input) : price.Limit;
        var outputs = price.Unit == "token" ? participants.Sum(p => p.Meter.Output) : 0;
        if (inputs < 1 || inputs > price.Limit || outputs > price.OutputLimit || price.Unit == "token" && outputs <= 0)
            throw new InvalidDataException("Accepted work exceeds the agreed limits.");
        var seconds = price.Seconds(inputs, outputs);
        var cost = price.Cost(inputs, outputs);
        var standard = price.Components();
        var cpu = price.Components(fallbackToCpu: true);
        // A graph pays one compile pool and training pays one reduction pool. Neither grows
        // with the number of machines or attempts.
        int compilers = 0, reducers = 0;
        decimal total = 0;
        foreach (var p in participants)
        {
            if (!TrainingBilling.ValidMeter(price, p.Meter))
                throw new InvalidDataException("Training contribution does not match the approved execution profile.");
            if (p.Meter.Phase == "compile") ++compilers;
            else if (p.Meter.Phase == "training-aggregate") ++reducers;
            else
            {
                var effort = Effort(price, p.Meter);
                if (effort <= 0) throw new InvalidDataException("A contribution must contain useful work.");
                total += effort;
            }
        }
        if (total <= 0) throw new InvalidDataException("A task must deliver more than preparation or reduction.");
        var remainder = 1m - (compilers > 0 ? .05m : 0) - (reducers > 0 ? .10m : 0);
        var lines = new Line[participants.Count];
        var fractions = new decimal[participants.Count];
        decimal unrounded = 0;
        for (var index = 0; index < participants.Count; index++)
        {
            var p = participants[index];
            var m = p.Meter;
            var w = m.Phase switch
            {
                "compile" => .05m / compilers,
                "training-aggregate" => .10m / reducers,
                _ => Effort(price, m) / total * remainder
            };
            var normalized = w * seconds;
            // Training rounds reuse the same allocation. Independent pipelines have the same
            // per-example memory allowance even when they generate different numbers of tokens.
            var memoryWeight = m.Phase switch
            {
                "training" or "training-aggregate" or "training-stage" or "training-step" => 1m,
                "pipeline" => 1m / participants.Count,
                _ => w
            };
            var ram = Fraction(m.RamBytes, price.RamBytes * memoryWeight);
            var video = Fraction(m.VideoBytes, price.VideoBytes * memoryWeight);
            if (m.Shared && m.Engine == "npu" && price.Profile == "unified")
            {
                ram = Fraction(Math.Max(m.RamBytes, m.VideoBytes), price.RamBytes * memoryWeight);
                video = 0;
            }
            var components = m.Engine == "cpu" && m.VideoBytes == 0 ? cpu : standard;
            var factor = components.Compute + components.Ram * ram + components.Video * video;
            var speed = m.ActiveSeconds < .000001m ? 0 : normalized / m.ActiveSeconds;
            var share = Math.Clamp(.75m + .10m * speed, .80m, .90m);
            // Keep local effort in the denominator so its share never shifts to paid workers.
            var raw = p.OwnDevice ? 0m : cost * w * factor;
            unrounded += raw;
            fractions[index] = raw - Floor(raw);
            lines[index] = new Line(p.SubtaskId, m.Engine, m.Phase, w, normalized, m.ActiveSeconds,
                speed, ram, video, factor, share, Floor(raw), 0);
        }

        // Deterministic largest remainders preserve the total down to a trillionth of a dollar.
        var target = Math.Min(price.Maximum, Floor(unrounded));
        var remaining = (int)((target - lines.Sum(l => l.Debit)) * Scale);
        foreach (var i in Enumerable.Range(0, lines.Length).OrderByDescending(i => fractions[i])
                     .ThenBy(i => lines[i].SubtaskId).Take(remaining))
            lines[i] = lines[i] with { Debit = lines[i].Debit + 1 / Scale };
        for (int i = 0; i < lines.Length; i++)
            lines[i] = lines[i] with { Credit = Floor(lines[i].Debit * lines[i].ProviderShare) };
        if (lines.Sum(l => l.Debit) > price.Maximum) throw new InvalidDataException("Charge exceeds reservation.");
        return lines;
    }
}
