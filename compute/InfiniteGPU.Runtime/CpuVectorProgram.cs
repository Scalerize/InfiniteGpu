using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>A dense CPU plan for a concrete shape. The plan holds no invocation buffers
/// and borrows inputs and initializers only during the call.</summary>
internal sealed class CpuVectorProgram
{
    private readonly TensorRegion _region;
    private readonly CpuVectorStep[] _steps;

    private CpuVectorProgram(TensorRegion region)
    {
        _region = region;
        _steps = new CpuVectorStep[region.Steps.Length];
        int[] last = RegionPlanner.LastUses(region);
        for (int i = 0; i < _steps.Length; ++i)
            _steps[i] = new(region.Steps[i], region, i, last);
    }

    internal static CpuVectorProgram? Create(TensorRegion region)
    {
        if (region.RequiresManaged || region.RequiresInputValidation ||
            region.Outputs.Any(id => id < region.InputCount || region.Values[id].Type != ScalarType.Float32)) return null;
        for (int i = 0; i < region.Steps.Length; i++)
            if (!CpuVectors.Supports(region, i)) return null;
        return new(region);
    }

    // Only select between CPU implementations after the placement decision. In particular
    // this must never downgrade a strict accelerator assignment or split a fused native graph.
    internal static bool Prefer(TensorRegion region, int threads, bool repeated = false)
    {
        if (threads < 1) return false;
        int maximum = threads == 1 ? 512 * 1024 : 16 * 1024;
        for (int i = 0; i < region.Steps.Length; i++)
        {
            int length = region.Values[region.InputCount + i].Bytes / sizeof(float);
            if (length > maximum) return false;
            switch (region.Steps[i].Operation.Kind)
            {
                case OperationKind.Acos or OperationKind.Atan when length > (repeated ? 1024 : 65536):
                case OperationKind.Pow when repeated && length > 65536:
                    return false;
            }
        }
        return true;
    }

    internal bool Prefer(int threads, bool repeated) => Prefer(_region, threads, repeated);

    internal float[][] Execute(IRegionInputs inputs, CancellationToken token)
    {
        var slots = new float[_region.Values.Length][];
        foreach (ref readonly var step in _steps.AsSpan())
        {
            token.ThrowIfCancellationRequested();
            step.Execute(slots, inputs, token);
        }
        var outputs = new float[_region.Outputs.Length][];
        for (int i = 0; i < outputs.Length; ++i)
            outputs[i] = slots[_region.Outputs[i]];
        return outputs;
    }
}
