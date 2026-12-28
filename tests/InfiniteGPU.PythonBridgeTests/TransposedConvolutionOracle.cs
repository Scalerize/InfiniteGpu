using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Compare the real ATen and functional calls in an isolated interpreter with their
/// bound CPU regions, and with an independent, input-driven scatter calculation.</summary>
internal static class TransposedConvolutionOracle
{
    internal const int Count = 28;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var functional = scope.Attr(scope.Attr(torch, "nn"), "functional");
        var compiler = new FxCompiler(scope, torch);
        var identities = new HashSet<(string, string)>();
        int calls = 0, values = 0;
        foreach (bool expanded in new[] { false, true })
        for (int axes = 1; axes <= 3; ++axes)
        {
            string direct = $"conv_transpose{axes}d";
            string overload = axes == 1 ? "" : "input";
            Compare(axes, expanded, direct, overload);
            Compare(axes, expanded, direct, overload, highLevel: true);
            Compare(axes, expanded, "convolution", "");
            Compare(axes, expanded, "_convolution", "");
            if (axes >= 2) Compare(axes, expanded, $"slow_{direct}", "");
        }
        if (calls != Count || identities.Count != 7 || values != 14_088)
            throw new InvalidDataException("A transposed convolution case was skipped.");
        Console.Error.WriteLine($"PASS {identities.Count} ATen transposed convolution signatures, {calls} FX/IPC calls, " +
            $"{values} exact FP32 values vs PyTorch and independent scatter, 1D/2D/3D, groups, bias, dilation and output padding.");

        void Compare(int axes, bool expanded, string name, string overload, bool highLevel = false)
        {
            using var f = new Frame();
            bool slow = name.StartsWith("slow_", StringComparison.Ordinal);
            int groups = expanded && !slow ? 2 : 1;
            int[] size = new[] { 3, 5, 3 }[..axes];
            int[] kernel = new[] { 3, 2, 3 }[..axes];
            int[] stride = expanded ? new[] { 2, 1, 2 }[..axes] : Enumerable.Repeat(1, axes).ToArray();
            int[] dilation = expanded ? new[] { 2, 1, 2 }[..axes] : Enumerable.Repeat(1, axes).ToArray();
            int[] pads = new[] { 1, 0, 1 }[..axes];
            int[] extra = expanded ? new[] { 1, 0, 1 }[..axes] : new int[axes];
            int batches = expanded ? 1 : 2;
            int channels = expanded ? 4 : 2;
            int outputs = 3 * groups;
            var input = Sample([batches, channels, .. size], 7);
            var weight = Sample([channels, outputs / groups, .. kernel], 11);
            FxTensor[] tensors = expanded ? [input, weight, Sample([outputs], 13)] : [input, weight];
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var target = highLevel ? f.Attr(functional, name) :
                f.Attr(f.Attr(aten, name), overload.Length == 0 ? "default" : overload);
            var none = f.Attr(f.Import("builtins"), "None");
            nint Series(int[] numbers) => f.Tuple(numbers.Select(f.Integer).ToArray());
            nint[] Args(bool symbolic)
            {
                var args = tensors.Select((t, i) => symbolic
                    ? f.Invoke(graph, "placeholder", f.String($"arg{i}")) : codec.Write(t)).ToArray();
                nint x = args[0], w = args[1], bias = expanded ? args[2] : none;
                nint steps = Series(stride), pad = Series(pads), tail = Series(extra), spacing = Series(dilation);
                if (slow) return [x, w, Series(kernel), bias, steps, pad, tail, spacing];
                if (name is "convolution" or "_convolution")
                {
                    nint[] generic = [x, w, bias, steps, pad, spacing, f.Boolean(true), tail, f.Integer(groups)];
                    var off = f.Boolean(false);
                    return name == "convolution" ? generic : [.. generic, off, off, off, off];
                }
                return [x, w, bias, steps, pad, tail, f.Integer(groups), spacing];
            }
            Console.Error.WriteLine($"Checking {(highLevel ? "functional" : "aten")}.{name} {axes}D, groups={groups}, bias={expanded}.");
            f.Invoke(graph, "output", f.Invoke(graph, "call_function", target, f.Tuple(Args(true))));
            var plan = compiler.Read(f, calls, module);
            var call = plan.Region.Steps.Single().Call;
            if (call == null || call.Name != name || call.Overload != overload ||
                !plan.TensorArguments.SequenceEqual(Enumerable.Range(0, tensors.Length)))
                throw new InvalidDataException("Incorrect FX transposed convolution overload.");
            var bound = FxBinding.ForExecution(plan.Region, tensors, 1 << 20, false, default);
            var operation = bound.Program.Steps.Single();
            if (operation.Operation is not TransposedConvolution convolution ||
                !ReferenceEquals(call.Resolve(), operation.Contract?.Schema) ||
                convolution.Groups != groups || convolution.HasBias != expanded ||
                convolution.Padding != PaddingMode.Explicit ||
                !convolution.Axes.SequenceEqual(Enumerable.Range(0, axes)
                    .Select(i => new WindowAxis(stride[i], dilation[i], pads[i], pads[i]))) ||
                !convolution.OutputPadding.SequenceEqual(extra.Select(i => (long)i)))
                throw new InvalidDataException("The selected source or transposed convolution descriptor changed.");
            int budget = 1 << 20;
            var native = codec.Read(f.Call(target, Args(false)), ref budget);
            var result = executor.Execute(plan.Region, tensors, default).Single();
            var reference = Scatter(tensors, stride, pads, extra, dilation, groups);
            foreach (var observed in new[] { native, result })
            {
                if (observed.Type != reference.Type || !observed.Shape.SequenceEqual(reference.Shape) ||
                    !MemoryMarshal.Cast<byte, float>(observed.Data).SequenceEqual(MemoryMarshal.Cast<byte, float>(reference.Data)))
                    throw new InvalidDataException($"Transposed convolution mismatch for {name}.");
            }
            values += reference.Data.Length / sizeof(float);
            identities.Add((name, overload));
            calls++;
        }
    }

    // Dyadic input values keep every sum exact regardless of the native accumulation order.
    private static FxTensor Sample(int[] shape, int factor)
    {
        float[] data = new float[Size(shape)];
        for (int i = 0; i < data.Length; ++i) data[i] = ((i * factor + factor) % 23 - 11) / 8f;
        return new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
    }

    private static int Size(int[] dimensions) => dimensions.Aggregate(1, (a, b) => checked(a * b));

    private static FxTensor Scatter(FxTensor[] args, int[] stride, int[] padding, int[] extra, int[] dilation, int groups)
    {
        int[] source = args[0].Shape, weights = args[1].Shape;
        int batch = source[0], inChannels = source[1], outChannels = weights[1] * groups;
        int[] spatial = source[2..], kernel = weights[2..], extent = new int[stride.Length];
        for (int d = 0; d < extent.Length; ++d)
            extent[d] = (spatial[d] - 1) * stride[d] - 2 * padding[d] + (kernel[d] - 1) * dilation[d] + extra[d] + 1;
        int inputPlane = Size(spatial), filterPlane = Size(kernel), outputPlane = Size(extent);
        var x = MemoryMarshal.Cast<byte, float>(args[0].Data);
        var w = MemoryMarshal.Cast<byte, float>(args[1].Data);
        var y = new float[batch * outChannels * outputPlane];
        if (args.Length == 3)
        {
            var bias = MemoryMarshal.Cast<byte, float>(args[2].Data);
            for (int i = 0; i < y.Length; i++) y[i] = bias[i / outputPlane % outChannels];
        }
        for (int n = 0; n < batch; n++)
        for (int ic = 0; ic < inChannels; ic++)
        for (int oc = 0; oc < weights[1]; oc++)
        for (int p = 0; p < inputPlane; p++)
        for (int k = 0; k < filterPlane; k++)
        {
            int pos = 0, multiplier = 1, index = p, tap = k;
            for (int d = spatial.Length - 1; d >= 0; --d)
            {
                int coordinate = (index % spatial[d]) * stride[d] + (tap % kernel[d]) * dilation[d] - padding[d];
                if ((uint)coordinate >= extent[d]) { pos = -1; break; }
                pos += coordinate * multiplier;
                multiplier *= extent[d];
                index /= spatial[d];
                tap /= kernel[d];
            }
            if (pos < 0) continue;
            int channel = (ic / (inChannels / groups)) * weights[1] + oc;
            y[(n * outChannels + channel) * outputPlane + pos] +=
                x[(n * inChannels + ic) * inputPlane + p] * w[(ic * weights[1] + oc) * filterPlane + k];
        }
        return new(FxElementType.Float32, [batch, outChannels, .. extent], MemoryMarshal.AsBytes(y.AsSpan()).ToArray());
    }
}
