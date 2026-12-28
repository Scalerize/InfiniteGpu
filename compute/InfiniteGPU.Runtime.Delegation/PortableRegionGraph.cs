using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using Onnx;
using static InfiniteGPU.Contracts.Models.WorkerEngineProfileDto;

namespace InfiniteGPU.Runtime.Delegation;

/// <summary>Transport for an admitted, fixed-shape program shared by the desktop and phone workers.</summary>
public static class PortableRegionGraph
{
    public const int MaximumGraphBytes = RegionProgramLimits.GraphBytes;
    public const int MaximumPorts = RegionProgramLimits.Ports;

    internal static string Phase(TensorRegion region) => region.Phase switch
    {
        RegionPhase.Inference => "inference",
        RegionPhase.Forward => "forward",
        RegionPhase.Backward => "backward",
        _ => throw new NotSupportedException("Unsupported region phase.")
    };

    private static RegionWorkload Work(TensorRegion region) =>
        new(RegionWork.Estimate(region, out var arithmetic), region.TensorBytes, region.Steps.Length,
            region.Values.All(static v => v.Type == ScalarType.Float32))
        { Phase = Phase(region), Arithmetic = arithmetic };

    // The byte-oriented NPY port does not identify a logical precision. Check the
    // typed program, including intermediate results, on both sides of the lease.
    private static bool Fits(TensorRegion region, RegionWorkload work) =>
        work.FitsPortableRegion() && SupportsTypes(region);

    private static bool SupportsTypes(TensorRegion region)
    {
        bool reduced = false;
        for (int i = 0; i < region.Values.Length; i++)
        {
            switch (region.Values[i].Type)
            {
                case ScalarType.Bool or ScalarType.UInt8 or ScalarType.Int8 or ScalarType.Int32 or
                    ScalarType.Int64 or ScalarType.UInt64 or ScalarType.Float32 or ScalarType.Float64 or ScalarType.Complex64:
                    break;
                case ScalarType.Float8E4M3FN when i < region.InputCount && !region.Outputs.Contains(i):
                case ScalarType.BFloat16 when i >= region.InputCount && region.Outputs.Contains(i) &&
                    region.Steps[i - region.InputCount].Operation is MatrixRoutine { Function: MatrixFunction.GroupedFloat8 }:
                case ScalarType.Float16 or ScalarType.BFloat16 when (i < region.InputCount
                    ? !region.Outputs.Contains(i) : region.Steps[i - region.InputCount].Operation is
                        MatrixRoutine { Tiled: true } or MatrixRoutine { MixedPrecision: true }):
                case ScalarType.Int16 when i >= region.InputCount && region.Outputs.Contains(i) &&
                    region.Steps[i - region.InputCount].Operation is MatrixRoutine
                        { Function: MatrixFunction.SparseTile or MatrixFunction.SparseAbsTile, Projection: 1 or 3 }:
                    reduced = true;
                    break;
                default:
                    return false;
            }
        }
        if (reduced && (!region.RequiresManaged || region.Phase != RegionPhase.Inference)) return false;
        foreach (var step in region.Steps)
        {
            if (step.Operation is ControlFlow control && (!SupportsTypes(control.Body) ||
                control.Alternative != null && !SupportsTypes(control.Alternative))) return false;
            // MatrixLayout already validates the dimensions, FP32 scales and mask type.
            if (!reduced) continue;
            for (int slot = 0; slot < step.Inputs.Length; slot++)
            {
                var type = region.Values[step.Inputs[slot]].Type;
                if (type == ScalarType.Int16) return false;
                if (type == ScalarType.Float8E4M3FN &&
                    (slot > 1 || step.Operation is not MatrixRoutine { ScaledFloat8: true })) return false;
                if (type is ScalarType.Float16 or ScalarType.BFloat16)
                {
                    if (step.Operation is MatrixRoutine { Tiled: true } && slot == 0) continue;
                    if (step.Operation is MatrixRoutine { MixedPrecision: true } && slot is 0 or 2 or 3) continue;
                    return false;
                }
            }
        }
        return true;
    }

    public static byte[] Compile(TensorRegion region, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Fits(region, Work(region))) throw Invalid();
        return RegionModel.CompileProgram(region, ct);
    }

    // Only attempt the portable representation once per layout. Programs outside the
    // portable lease still use the full desktop path and its existing execution budgets.
    internal static (byte[] Graph, RegionWorkload Workload) Prepare(TensorRegion region, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var work = Work(region);
        if (Fits(region, work))
        {
            try
            {
                byte[] bytes = RegionModel.CompileProgram(region, ct);
                return (bytes, work with { PortableProfile = PortableRegionProfile });
            }
            catch (InvalidDataException)
            {
                // A fixed resource or encoding bound excluded this program.
            }
        }
        byte[] graph = region.RequiresManaged ? RegionModel.CompileCpu(region, ct) : RegionModel.Compile(region, ct);
        return (graph, work);
    }

    public static RegionWorkload Describe(TensorRegion region, byte[] graph, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var work = Work(region);
        if (graph.Length is 0 or > MaximumGraphBytes || !Fits(region, work)) return work;
        try
        {
            // A length or an operation name cannot prove that the bytes describe this program.
            if (graph.AsSpan().SequenceEqual(RegionModel.CompileProgram(region, ct)))
                return work with { PortableProfile = PortableRegionProfile };
        }
        catch (InvalidDataException)
        {
            // Desktop-only graph.
        }
        return work;
    }

    public static TensorRegion Read(byte[] graphBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (graphBytes is not { Length: > 0 and <= MaximumGraphBytes }) throw Invalid();
        try
        {
            var model = ModelProto.Parser.ParseFrom(graphBytes);
            var program = RegionModel.ReadProgram(model, graphBytes, PortableTensorBytes, ct);
            if (!Fits(program, Work(program))) throw Invalid();
            return program;
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new InvalidDataException("Malformed portable region.", ex);
        }
    }

    public static byte[] Header(TensorSpec spec) => RegionPackage.Header(spec);

    /// <summary>Use the actual, checked shape for a returned tensor, including empty selections.</summary>
    public static byte[] Header(TensorSpec spec, ReadOnlySpan<long> dimensions) =>
        RegionPackage.Header(spec, dimensions);

    private static InvalidDataException Invalid() => new("Unsupported portable region.");
}
