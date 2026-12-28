using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Timings for one native MatMul signature. Forward borrows a transposed weight,
/// input differentiation borrows its original layout. Each has an independent decision.</summary>
internal readonly record struct ProjectionSample(int Rows, bool Backward, long CpuTicks, long ColdTicks,
    long WarmTicks, bool Verified)
{
    internal bool PreferDevice(ExecutionTarget target, long storage, long scratch, long budget, int reuse)
    {
        var timing = new ProjectionTiming(CpuTicks, ColdTicks, WarmTicks);
        if (!Verified || !timing.Valid || reuse < 1 || scratch < 0 ||
            target.Processor is not (Processor.Gpu or Processor.Npu)) return false;
        var accelerator = new RegionCost(timing.Warm, timing.SetupTicks(reuse), 0, 0, scratch, 0);
        RegionCandidate cpu = new(new(Processor.Cpu, "TorchSharp"), new(CpuTicks, 0, 0, 0, 0, 0), 0, 0);
        RegionCandidate alternative = new(target, accelerator, storage, budget);
        return RegionPlanner.Select([cpu, alternative], new(null, true))?.Target == target;
    }
}

/// <summary>Calibrate before loading model data. A probe cannot observe or consume the model's RNG state.
/// The caller disposes the probe and opens a separate stage-owned matrix cache for application data.</summary>
internal sealed class ProjectionCalibration
{
    // At most six FP32 matrices per width plus the shared input and output buffers:
    // 6 * (1024² + 256²) * 4 + 2 * 128 * 1024 * 4 = 26.5 MiB.
    internal const long ProbeBytes = (long)ProcessBudget.ProjectionProbeMiB << 20;
    private const int CompactWidth = 256;
    private readonly ExecutionTarget _target;
    private readonly ScalarType _dtype;
    private readonly long _budget;
    private readonly int _width;
    private readonly int _reuse;
    private readonly ProjectionSample[] _samples;
    private readonly ProjectionSample[] _compact;
    internal ReadOnlySpan<ProjectionSample> Samples => _samples;
    internal ReadOnlySpan<ProjectionSample> CompactSamples => _compact;

    // Export fixed synthetic sizes exclusively. Neither actual sequence lengths nor
    // user tensors, model dimensions, hashes or labels are part of the offer.
    internal ProjectionTimingsDto? Timings()
    {
        int rows = _samples.Length == 0 ? 0 : _samples[^1].Rows;
        ProjectionTiming? forward = null, backward = null, single = null;
        foreach (var sample in _samples)
        {
            if (!sample.Verified) continue;
            var timing = new ProjectionTiming(sample.CpuTicks, sample.ColdTicks, sample.WarmTicks);
            if (!sample.Backward && sample.Rows == 1) single = timing;
            if (sample.Rows != rows) continue;
            if (sample.Backward) backward = timing;
            else forward = timing;
        }
        if (forward is not { } value || single is not { } decode) return null;
        var result = new ProjectionTimingsDto(_dtype == ScalarType.Float32 ? 4 : 2, _width, rows, value, backward, decode);
        return result.Valid ? result : null;
    }

    private ProjectionCalibration(ExecutionTarget target, ScalarType dtype, long budget, int width, int reuse,
        ProjectionSample[] samples, ProjectionSample[] compact) =>
        (_target, _dtype, _budget, _width, _reuse, _samples, _compact) =
            (target, dtype, budget, width, reuse, samples, compact);

    internal static ProjectionCalibration Measure(IFrozenLinearDevice probe, ExecutionTarget target, long budget,
        ScalarType dtype, int width, int rows, bool training, int reuse, CancellationToken ct)
    {
        if (target.Processor is not (Processor.Gpu or Processor.Npu) ||
            dtype is not (ScalarType.Float32 or ScalarType.BFloat16) || width <= 0 || rows <= 0 || reuse <= 0)
            throw new ArgumentException("Invalid projection profile.");
        ct.ThrowIfCancellationRequested();
        width = ProjectionTimingsDto.ProbeWidth(width);
        rows = ProjectionTimingsDto.ProbeRows(rows);
        if (budget < ProbeBytes) return new(target, dtype, budget, width, reuse, [], []);
        return new(target, dtype, budget, width, reuse, Sample(width), Sample(CompactWidth));

        ProjectionSample[] Sample(int dimension)
        {
            ct.ThrowIfCancellationRequested();
            var samples = new List<ProjectionSample>(6);
            using var scope = NewDisposeScope();
            using var frozen = no_grad();
            var source = arange(dimension * dimension, dtype: ScalarType.Float32).view(dimension, dimension)
                .mul_(0.03125).sin_().mul_(0.01).to_type(dtype);
            foreach (int count in new[] { 1, Math.Min(16, rows), rows }.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                var input = arange(count * dimension, dtype: ScalarType.Float32).view(count, dimension)
                    .mul_(0.17).cos_().to_type(dtype);
                samples.Add(Compare(probe, source, input, false, ct));
                if (training) samples.Add(Compare(probe, source, input, true, ct));
            }
            return [.. samples];
        }
    }

    private static ProjectionSample Compare(IFrozenLinearDevice device, Tensor source, Tensor input,
        bool backward, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var weight = source.clone();
        int rows = checked((int)input.size(0));
        bool blocked = backward && FrozenLinear.UseBlockedGradient(weight);
        Tensor Reference() => backward ? input.mm(weight) : F.linear(input, weight);
        bool TryRun(out Tensor value) => backward
            ? device.TryBackward(input, weight, out value)
            : device.TryForward(input, weight, out value);
        var expected = Reference();
        bool Valid(Tensor actual) => actual is { IsInvalid: false } && actual.is_cpu() &&
            actual.dtype == expected.dtype && actual.shape.AsSpan().SequenceEqual(expected.shape) &&
            actual.allclose(expected, input.dtype == ScalarType.BFloat16 ? .01 : 1e-4,
                input.dtype == ScalarType.BFloat16 ? .002 : 5e-5);
        var rejected = new ProjectionSample(rows, backward, 0, 0, 0, false);
        long start = Stopwatch.GetTimestamp();
        if (!TryRun(out var cold)) return rejected;
        long setup = Elapsed(start);
        if (!Valid(cold)) return rejected;
        Span<long> cpu = stackalloc long[3], accelerator = stackalloc long[3];
        for (int i = 0; i < cpu.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            start = Stopwatch.GetTimestamp();
            // Compare against the actual BF16 CPU fallback where it is enabled. Keep
            // the independent LibTorch product as the numerical oracle for both paths.
            using var baseline = blocked ? FrozenLinear.Gradient(input, weight) : Reference();
            cpu[i] = Elapsed(start);
            if (blocked && !Valid(baseline)) return rejected;
            start = Stopwatch.GetTimestamp();
            if (!TryRun(out var actual)) return rejected;
            accelerator[i] = Elapsed(start);
            using (actual)
                if (!Valid(actual)) return rejected;
        }
        cpu.Sort();
        accelerator.Sort();
        return new(rows, backward, cpu[1], setup, accelerator[1], true);
    }

    private static long Elapsed(long start) => Math.Max(1, Stopwatch.GetElapsedTime(start).Ticks);

    internal bool Useful => _samples.Any(s => Prefer(s, _width, _width, s.Rows)) ||
        _compact.Any(s => Prefer(s, CompactWidth, CompactWidth, s.Rows));

    private bool Prefer(ProjectionSample sample, long inputs, long outputs, long rows)
    {
        long storage = inputs * outputs * (_dtype == ScalarType.Float32 ? 4 : 2);
        long scratch = sizeof(float) * rows * (inputs + outputs);
        return sample.PreferDevice(_target, storage, scratch, _budget, _reuse);
    }

    private bool Eligible(Tensor input, Tensor weight, bool backward)
    {
        if (input.dtype != _dtype || weight.dtype != _dtype || !input.is_cpu() || !weight.is_cpu() ||
            weight.requires_grad || !weight.is_contiguous() || input.dim() != 2 || weight.dim() != 2 ||
            input.size(1) != weight.size(backward ? 0 : 1) || input.size(0) is < 1 or > 8192) return false;
        long rows = input.size(0), left = weight.size(0), right = weight.size(1);
        // A narrow key/value head must earn placement on its own probe. Do not copy
        // an observed win on a large square matrix to small projections.
        bool compact = weight.numel() < 128L * 1024;
        int width = compact ? CompactWidth : _width;
        if (left < width / 4 || right < width / 4 || left > 16L * width || right > 16L * width) return false;
        ProjectionSample? nearest = null;
        foreach (var sample in compact ? _compact : _samples)
        {
            // Decode kernels and tiled kernels use different dispatches. Never extrapolate one to the other.
            if (sample.Backward != backward || !backward && (sample.Rows <= 3) != (rows <= 3)) continue;
            if (nearest is not { } previous || Math.Abs(rows - sample.Rows) < Math.Abs(rows - previous.Rows))
                nearest = sample;
        }
        return nearest is { } choice && Prefer(choice, left, right, rows);
    }

    internal IFrozenLinearDevice Bind(IFrozenLinearDevice device) => new Calibrated(this, device);

    private sealed class Calibrated(ProjectionCalibration profile, IFrozenLinearDevice device) : IFrozenLinearDevice
    {
        public bool TryForward(Tensor input, Tensor weight, out Tensor output)
        {
            output = null!;
            return profile.Eligible(input, weight, false) && device.TryForward(input, weight, out output);
        }

        public bool TryBackward(Tensor gradient, Tensor weight, out Tensor output)
        {
            output = null!;
            return profile.Eligible(gradient, weight, true) && device.TryBackward(gradient, weight, out output);
        }
    }
}
