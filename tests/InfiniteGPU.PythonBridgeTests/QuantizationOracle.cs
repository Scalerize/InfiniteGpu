using System.Runtime.InteropServices;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class QuantizationOracle
{
    internal const int Count = 7;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var dispatcher = new AtenDispatcher(scope, torch, aten, scope.Import("builtins"));
        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        var left = scope.Invoke(graph, "placeholder", scope.String("left"));
        var right = scope.Invoke(graph, "placeholder", scope.String("right"));
        var slots = new Dictionary<nint, int> { [left] = 0, [right] = 1 };
        int calls = 0, elements = 0;
        Compare(.5f, 3, 0, 7);
        Compare(.125f, -11, -128, 127);
        Compare(.1f, 127, 0, 255);
        Compare(.07f, 0, -127, 127);
        Compare(2f, 33, 0, 65535);
        Backward("fake_quantize_per_tensor_affine_cachemask_backward");
        Backward("fake_quantize_per_channel_affine_cachemask_backward");
        if (calls != Count) throw new InvalidDataException("Incomplete native quantization coverage.");
        Console.Error.WriteLine($"PASS {calls} quantization calls, {elements} exact values against native PyTorch.");

        void Compare(float scale, int zero, int low, int high)
        {
            using var f = new Frame();
            var value = f.Call(f.Attr(f.Import("builtins"), "float"),
                f.String(scale.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
            float[] data = [float.NegativeInfinity, -200001, -1.5f * scale, -.5f * scale, -0f, 0f, .5f * scale, 1.5f * scale,
                2.5f * scale, 200001, float.PositiveInfinity, float.NaN,
                .. Enumerable.Range(-160, 320).Select(i => (i + .5f) * scale)];
            var tensor = new FxTensor(FxElementType.Float32, [data.Length], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
            Verify(f, "fake_quantize_per_tensor_affine", [tensor], [value, f.Integer(zero), f.Integer(low), f.Integer(high)]);
        }

        void Backward(string name)
        {
            using var f = new Frame();
            float[] data = [.. Enumerable.Range(-24, 48).Select(i => i * .125f)];
            var tensor = new FxTensor(FxElementType.Float32, [2, 4, 6], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
            var mask = new FxTensor(FxElementType.Bool, [2, 4, 6],
                [.. Enumerable.Range(0, data.Length).Select(i => (byte)(i % 3 == 0 ? 1 : 0))]);
            Verify(f, name, [tensor, mask], []);
        }

        void Verify(Frame f, string name, FxTensor[] inputs, nint[] literals)
        {
            var codec = new Tensors(f, torch);
            var function = f.Attr(f.Attr(aten, name), "default");
            var arguments = inputs.Select(t => codec.Write(t)).Concat(literals).ToArray();
            var native = f.Call(function, arguments);
            int budget = 1 << 20;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            nint[] symbols = inputs.Length == 1 ? [left] : [left, right];
            var step = dispatcher.Read(f, "call_function", function, f.Tuple([.. symbols, .. literals]),
                f.Own(Api.PyDict_New()), slots);
            if (step.Call?.Name != name || step.Call.Overload != "")
                throw new InvalidDataException("The selected quantization signature changed.");
            var actual = executor.Execute(new(calls++, inputs.Length, [step], [inputs.Length]), inputs, default).Single();
            if (expected.Type != actual.Type || !expected.Shape.AsSpan().SequenceEqual(actual.Shape) ||
                expected.Data.Length != actual.Data.Length)
                throw new InvalidDataException("Unexpected quantization result layout.");
            var a = MemoryMarshal.Cast<byte, float>(expected.Data);
            var b = MemoryMarshal.Cast<byte, float>(actual.Data);
            for (int i = 0; i < a.Length; i++)
                if (BitConverter.SingleToUInt32Bits(a[i]) != BitConverter.SingleToUInt32Bits(b[i]))
                    throw new InvalidDataException($"Mismatch on {name}, call {calls}, element {i}, expected {a[i]:R}, received {b[i]:R}.");
            elements += a.Length;
        }
    }
}
