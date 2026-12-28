using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

internal sealed partial class ExecutionAdmission
{
    private byte[]? _commonProgram;
    private CheckedRegion? _checks;
    internal byte[]? CommonModel { get; private set; }

    private void ValidateCommonInputs(IReadOnlyList<Microsoft.ML.OnnxRuntime.NamedOnnxValue> inputs, CancellationToken token)
    {
        // A shape hit says nothing about a new index, scale or sequence length.
        CommonModel = null;
        if (_checks == null || _checks.Supports(inputs, token)) CommonModel = _commonProgram;
    }
    internal byte[]? NpuExpansion { get; private set; }
    internal bool DirectMlEligible { get; private set; }
    internal byte[]? DirectMlModel { get; private set; }

    // Validate every alternative on the same concrete feeds. The original model and all
    // alternatives stay resident, but at most one graph executes at a time.
    private (long Peak, long Work, Fp32Workload Arithmetic) PreparePrograms(OnnxGraph graph,
        IReadOnlyDictionary<string, TensorLayout> feeds, long peak, CancellationToken token)
    {
        long reserved = _size;
        long work = 0;
        Fp32Workload arithmetic = default;
        bool gpuEligible = _prepareDirectMl && !RequiresExtendedCpu && !_nestedDeviceRewrite &&
            AcceleratorGraph.CanAdapt(graph);
        byte[]? gpu = null, npu = null, common = null;
        CheckedRegion? checks = null;
        CpuVectorProgram? vectors = null;
        if (gpuEligible && graph.Nodes.Any(AcceleratorGraph.RequiresAdaptation))
        {
            if (Images == null) gpu = Admit(() => AcceleratorGraph.Adapt(graph, token));
            gpuEligible = gpu != null;
        }
        if (_prepareNpu && !RequiresExtendedCpu && Images == null &&
            graph.Nodes.Any(static step => step.Semantics is RecurrentLayer) &&
            AcceleratorGraph.CanAdapt(graph, recurrentOnly: true))
        {
            // Never send a DirectML-specific numerical rewrite to another provider.
            npu = gpu != null && graph.Nodes.All(AcceleratorGraph.SameExpansion)
                ? gpu : Admit(() => AcceleratorGraph.Adapt(graph, token, recurrentOnly: true));
        }

        if (_program != null)
        {
            common = Executable;
            vectors = CpuVectorProgram.Create(_program);
            if (vectors != null || _program.RequiresInputValidation) checks = new CheckedRegion(_program);
            if (_program.Values.All(static v => v.Type == ScalarType.Float32))
            {
                work = RegionWork.Estimate(_program, out arithmetic);
                if (work == long.MaxValue) work = 0;
            }
        }
        else if (!RequiresExtendedCpu && Images == null && !graph.HasVariableSize &&
            _size <= _memoryBytes - peak && graph.Nodes.Length <= TensorRegion.MaximumSteps &&
            RegionBinding.TryBind(graph, _memoryBytes - reserved, token) is { } binding)
        {
            common = Admit(() => RegionExecutable.Build(graph, binding, token), binding.Program.TensorBytes);
            if (common != null)
            {
                vectors = CpuVectorProgram.Create(binding.Program);
                if (vectors != null || binding.Program.RequiresInputValidation) checks = new CheckedRegion(binding);
            }
            if (common != null && binding.Program.Values.All(static v => v.Type == ScalarType.Float32) &&
                !graph.Nodes.Any(static step => step.IsWeightPreparation))
            {
                work = RegionWork.Estimate(binding.Program, out arithmetic);
                if (work == long.MaxValue) work = 0;
            }
        }

        _checks = checks;
        _vectors = vectors;
        _executedVectors = false;
        _commonProgram = common;
        DirectMlEligible = gpuEligible;
        DirectMlModel = gpu;
        NpuExpansion = npu;
        return (peak, work, arithmetic);

        byte[]? Admit(Func<ModelProto?> build, long workspace = 0)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (build() is not { } model) return null;
                int length = model.CalculateSize();
                if (2L * length > _memoryBytes - reserved || length > _memoryBytes - peak) return null;
                var candidate = new OnnxGraph(model, feeds, new OnnxWeights(null), token, originalModel: model);
                if (!SameResults(graph, candidate)) return null;
                var window = new StageWindow(candidate);
                window.Measure(0, candidate.Nodes.Length);
                window.IncludeOriginalFeeds();
                long cost = Math.Max(window.RequiredFor(length), checked(length + workspace));
                if (cost > _memoryBytes - reserved) return null;
                token.ThrowIfCancellationRequested();
                var result = model.ToByteArray();
                peak = Math.Max(peak + length, reserved + cost);
                reserved += length;
                return result;
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or
                ArgumentException or OverflowException or InsufficientMemoryException)
            {
                // Optional lowering cannot invalidate the native graph on a different device.
                return null;
            }
        }
    }

    private static bool SameResults(OnnxGraph source, OnnxGraph candidate)
    {
        if (candidate.Results.Length != source.Results.Length) return false;
        for (int i = 0; i < source.Results.Length; i++)
        {
            var before = source.Results[i];
            var after = candidate.Results[i];
            if (before.Name != after.Name || before.Layout.ElementType != after.Layout.ElementType ||
                !before.Layout.Dimensions.AsSpan().SequenceEqual(after.Layout.Dimensions) ||
                !before.Layout.LowerDimensions.AsSpan().SequenceEqual(after.Layout.LowerDimensions)) return false;
        }
        return true;
    }
}
