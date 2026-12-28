using System.Collections.Immutable;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Mobile.Diagnostics;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>One specific FP32 operation. No model bytecode or user-provided shader reaches the driver.</summary>
internal sealed class PhoneConvolution(ExecutionTarget target, Func<bool> allowed,
    Func<Convolution, float[], float[], Func<bool>, float[]> execute) : IRegionBackend
{
    public ExecutionTarget Target => target;

    internal static bool Matches(Region graph) =>
        graph.InputCount == 2 && graph.Steps is [{ Operation: Convolution op, Inputs: [0, 1] }] &&
        graph.Outputs is [2] && graph.Values.All(v => v.Type == ScalarType.Float32) &&
        graph.Values[0].Dimensions is [1, 1, 3, 3] && graph.Values[1].Dimensions is [1, 1, 2, 2] &&
        graph.Values[2].Dimensions is [1, 1, 2, 2] && op.Axes.Length == 2 && op.Groups == 1 && !op.HasBias &&
        op.Padding == PaddingMode.Explicit && op.Axes.All(axis => axis == new WindowAxis(1, 1, 0, 0));

    internal static PhoneConvolution Vulkan(string verifiedRenderer, Func<bool> allowed) =>
        new(new(Processor.Gpu, "Vulkan"), allowed, (op, x, w, permitted) =>
        {
            var result = VulkanProbe.RunAsync(op, x, w, GpuProbeBudget.AllocationLimit, permitted)
                .GetAwaiter().GetResult();
            if (result.Renderer != verifiedRenderer) throw new InvalidDataException("Vulkan device changed.");
            return result.Output;
        });

    internal static PhoneConvolution Nnapi(NnapiConvolution.Device device, int index, Func<bool> allowed) =>
        new(new(NnapiProcessor(device.Type), "NNAPI", index), allowed,
            (op, x, w, permitted) => NnapiConvolution.Execute(device, op, x, w, false, permitted));

    // The NNAPI ACCELERATOR enum includes DSPs. It cannot establish an NPU placement.
    internal static Processor NnapiProcessor(int kind) => kind switch
    {
        2 => Processor.Cpu, 3 => Processor.Gpu, _ => Processor.Unverified
    };

    public ICompiledRegion Compile(Region graph, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Matches(graph) || !allowed()) throw new RegionUnavailableException(target);
        return new Compiled(target, (Convolution)graph.Steps[0].Operation, allowed, execute);
    }

    private sealed class Compiled(ExecutionTarget device, Convolution operation, Func<bool> allowed,
        Func<Convolution, float[], float[], Func<bool>, float[]> execute) : ICompiledRegion
    {
        public ExecutionTarget? ObservedTarget => device;
        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (inputs is not [{ Length: 36 }, { Length: 16 }]) throw new InvalidDataException();
            float[] x = MemoryMarshal.Cast<byte, float>(inputs[0]).ToArray();
            float[] w = MemoryMarshal.Cast<byte, float>(inputs[1]).ToArray();
            if (!x.All(float.IsFinite) || !w.All(float.IsFinite)) throw new InvalidDataException();
            bool Permitted() => !ct.IsCancellationRequested && allowed();
            if (!Permitted()) throw new OperationCanceledException();
            float[] output = execute(operation, x, w, Permitted);
            ct.ThrowIfCancellationRequested();
            if (!allowed() || output.Length != 4 || !output.All(float.IsFinite)) throw new InvalidDataException();
            return [MemoryMarshal.AsBytes(output.AsSpan()).ToArray()];
        }

        public void Dispose() { }
    }
}
