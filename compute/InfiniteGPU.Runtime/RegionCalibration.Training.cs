using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime;

/// <summary>Numeric qualification is local to these providers. Re-enumerating a device requires a new probe.</summary>
public sealed class TrainingMeasurements
{
    private readonly IRegionBackend[] _sources;
    private readonly TrainingRegionTimingsDto _timings;

    internal TrainingMeasurements(IRegionBackend[] sources, TrainingRegionTimingsDto timings) =>
        (_sources, _timings) = (sources, timings);

    public TrainingRegionTimingsDto Timings => new(Copy(_timings.Forward), Copy(_timings.Backward));

    public TrainingRegionTimingsDto For(IRegionBackend backend)
    {
        if (!_sources.Any(b => ReferenceEquals(b, backend)))
            throw new InvalidOperationException("The selected provider has not been measured.");
        return Timings;
    }

    private static OnnxTimingsDto? Copy(OnnxTimingsDto? timing) => timing == null ? null :
        new([.. timing.Cpu], [.. timing.Gpu], [.. timing.Npu]);
}

public sealed partial class RegionCalibration
{
    /// <summary>Probe a forward activation and a first-order vector-Jacobian product independently.</summary>
    public static TrainingMeasurements? MeasureTraining(IEnumerable<RegionHardware> devices,
        ExecutionPolicy policy, TimeSpan budget, CancellationToken cancellation)
    {
        if (budget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(budget));
        cancellation.ThrowIfCancellationRequested();
        return new Qualification(devices, policy, training: true).AdvanceTraining(budget, cancellation);
    }

    private static RegionMeasurement MeasurePoint(RegionHardware device, ProbeKind kind, int side,
        RegionPhase phase, CancellationToken ct)
    {
        if (phase == RegionPhase.Inference) return Test(device, kind, side, ct);
        ct.ThrowIfCancellationRequested();
        var kernel = new CalibrationProbe(kind, side);
        var probe = kernel.Program;
        bool backward = phase == RegionPhase.Backward;
        // A backward sample evaluates dX = (dY Wᵀ) ⊙ 1[X>0]. The same identity applies
        // to the adjoint pair Conv/ConvTranspose, with the opposite operation as the forward map.
        // The synthetic weight is already in the layout consumed by the corresponding adjoint.
        var inputs = probe.Values.Take(probe.InputCount).ToList();
        if (backward) inputs.Add(probe.Values[^1]);
        var activation = backward
            ? new RegionStep(new ActivationGradient(OperationKind.ThresholdGradient), [inputs.Count, inputs.Count - 1])
            : new RegionStep(new TensorOperation(OperationKind.Relu), [inputs.Count]);
        // The unqualified backend sees a fixed diagnostic graph, never a requester's training phase.
        var program = new TensorRegion(inputs.ToArray(), [probe.Steps.Single(), activation],
            [inputs.Count + 1], 8L << 20);
        return Test(device, kind, program, Data, ct, preserveInputs: true);

        (byte[][] Inputs, byte[] Expected) Data(int seed)
        {
            var (data, expected) = kernel.Data(seed);
            Span<float> reference = MemoryMarshal.Cast<byte, float>(expected);
            if (!backward)
            {
                for (int i = 0; i < reference.Length; i++) reference[i] = Math.Max(0, reference[i]);
                return (data, expected);
            }
            byte[] saved = new byte[expected.Length];
            Span<float> input = MemoryMarshal.Cast<byte, float>(saved);
            for (int i = 0; i < reference.Length; i++)
            {
                input[i] = ((i + seed) % 5) - 2;
                if (input[i] <= 0) reference[i] = 0;
            }
            return ([.. data, saved], expected);
        }
    }
}
