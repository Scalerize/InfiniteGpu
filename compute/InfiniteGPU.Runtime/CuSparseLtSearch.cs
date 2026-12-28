using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Optional local capability, independent of generic GPU execution.
/// Implementations own CUDA stream, descriptor and compressed storage lifetime.
/// Nothing about the native representation or plan ID is sent across a region boundary.</summary>
public interface ICuSparseLtBackend : IRegionBackend
{
    /// <summary>Run cusparseLtMatmulSearch on this device with private compression of the left
    /// operand, separate Int32 output and no bias or transposition. Return null if unavailable.
    /// No compression, workspace or result allocation may exceed the combined reservation.</summary>
    CuSparseLtSelection? SearchInt8(CuSparseLtProblem problem, ReadOnlySpan<sbyte> left,
        ReadOnlySpan<sbyte> right, CancellationToken cancellation);
}

public readonly record struct CuSparseLtProblem(int Rows, int Depth, int Columns, long ReservationBytes);

/// <summary>Measured choice for the current provider and invocation only. AlgorithmLimit
/// is the exclusive upper bound returned by CUSPARSELT_MATMUL_ALG_CONFIG_MAX_ID.</summary>
public sealed record CuSparseLtSelection(ExecutionTarget Device, Version LibraryVersion, int AlgorithmId,
    int AlgorithmLimit, int SplitK, int SplitKMode, long PeakBytes, TimeSpan SearchElapsed)
{
    internal bool Matches(ExecutionTarget current, CuSparseLtProblem problem) =>
        current is { Processor: Processor.Gpu, Index: >= 0 } && Device == current &&
        !string.IsNullOrWhiteSpace(Device.Provider) && LibraryVersion != null && LibraryVersion >= new Version(0, 5, 2) &&
        AlgorithmId >= 0 && AlgorithmId < AlgorithmLimit &&
        (SplitK == -1 || SplitK > 0 && SplitK <= problem.Depth) &&
        PeakBytes > 0 && PeakBytes <= problem.ReservationBytes && SearchElapsed > TimeSpan.Zero;
}

/// <summary>Only an explicit provider can answer the ATen search query. A CPU
/// product or a generic GPU benchmark is never an algorithm selection.</summary>
public static class CuSparseLtSearch
{
    public static CuSparseLtSelection? Select(IRegionBackend backend, ExecutionPolicy policy,
        TensorRegion pair, ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(pair);
        if (!policy.AcceleratorsAllowed || policy.Required is not (null or Processor.Gpu) ||
            backend.Target is not { Processor: Processor.Gpu, Index: >= 0 }) return null;
        if (pair is not { Phase: RegionPhase.Inference, InputCount: 2, Outputs: [2],
                Steps: [{ Inputs: [0, 1], Operation: MatrixRoutine { Function: MatrixFunction.PairedStructuredProduct } }] } ||
            left.Length != pair.Values[0].Bytes || right.Length != pair.Values[1].Bytes)
            throw new InvalidDataException("A bound Int8 2:4 producer-consumer pair is required.");
        var target = backend.Target;
        if (backend.Bind(pair) is not ICuSparseLtBackend selected || selected.Target != target) return null;
        long reservation = selected.RequiredBytes(pair);
        // Includes both dense inputs, private compression, result and all
        // temporary buffers. The default IRegionBackend estimate omits compression.
        if (reservation <= pair.TensorBytes || reservation > pair.TensorBudget) return null;
        ManagedLinearAlgebra.ValidateStructured(left, cancellation);
        var problem = new CuSparseLtProblem((int)pair.Values[0].Dimensions[0], (int)pair.Values[0].Dimensions[1],
            (int)pair.Values[1].Dimensions[1], reservation);
        var choice = selected.SearchInt8(problem, left, right, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (choice == null || selected.Target != target || backend.Target != target) return null;
        if (!choice.Matches(target, problem)) throw new InvalidDataException("Invalid cuSPARSELt search evidence.");
        return choice;
    }
}

