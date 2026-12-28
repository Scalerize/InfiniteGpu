using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class GridOracle
{
    internal const int Count = 2 * 2 * 2 + (3 + 2) * 3 * 2 * 3;

    internal static void Exercise(IRegionExecutor executor, LibrarySchema schema)
    {
        bool volume = schema.Name == "grid_sampler_3d";
        bool affine = schema.Name == "affine_grid_generator";
        FxTensor[] inputs = affine ? [Float([1, 2, 3], [1, 0, 0, 0, 1, 0])] :
            [Float(volume ? [1, 1, 2, 1, 2] : [1, 1, 2, 2], [1, 2, 3, 4]),
             volume ? Float([1, 1, 1, 1, 3], [0, 0, 0]) : Float([1, 1, 1, 2], [0, 0])];
        var flag = new AtenFlag("align_corners", true);
        AtenArguments attributes = affine ? new(new AtenIntegers("size", [1, 1, 2, 2]), flag)
            : new(new AtenInteger("interpolation_mode", 0), new AtenInteger("padding_mode", 1), flag);
        var call = new FxAtenCall(schema.Name, schema.Overload, affine ? [0] : [0, 1], attributes);
        var graph = new FxRegion(0, inputs.Length, [new(FxOp.Aten, 0, Call: call)], [inputs.Length]);
        var output = new FxRegionExecutor(executor, default, 4096).Execute(graph, inputs, default).Single();
        ReadOnlySpan<float> expected = affine ? [-1, -1, 1, -1, -1, 1, 1, 1] : [2.5f];
        if (!MemoryMarshal.Cast<byte, float>(output.Data).SequenceEqual(expected))
            throw new InvalidDataException($"Grid result mismatch for {schema.Name}.");
    }

    private static FxTensor Float(int[] shape, float[] items) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(items.AsSpan()).ToArray());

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
        var dispatcher = new AtenDispatcher(scope, torch, aten, scope.Import("builtins"));
        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        nint[] symbols = [scope.Invoke(graph, "placeholder", scope.String("x")),
            scope.Invoke(graph, "placeholder", scope.String("grid"))];
        var slots = symbols.Select((symbol, i) => (symbol, i)).ToDictionary(x => x.symbol, x => x.i);
        int calls = 0, elements = 0;
        float maximum = 0;
        foreach (bool volume in new[] { false, true })
        foreach (bool aligned in new[] { false, true })
        {
            Compare("affine_grid_generator", volume, aligned);
            Compare("affine_grid", volume, aligned);
            for (int mode = 0; mode < (volume ? 2 : 3); ++mode)
            for (int padding = 0; padding < 3; ++padding)
            {
                Compare("grid_sample", volume, aligned, mode, padding);
                Compare("grid_sampler", volume, aligned, mode, padding);
                Compare(volume ? "grid_sampler_3d" : "grid_sampler_2d", volume, aligned, mode, padding);
            }
        }
        if (calls != Count) throw new InvalidDataException("A grid combination was missed.");
        Console.Error.WriteLine($"PASS {calls} grid calls, {elements} FP32 values, maximum error {maximum:R} vs PyTorch.");

        void Compare(string name, bool volume, bool aligned, int mode = -1, int padding = -1)
        {
            bool highLevel = name is "grid_sample" or "affine_grid";
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var function = highLevel ? f.Attr(functional, name) : f.Attr(f.Attr(aten, name), "default");
            var kwargs = f.Own(Api.PyDict_New());
            Keyword("align_corners", f.Boolean(aligned));
            FxTensor[] inputs;
            if (mode == -1)
            {
                inputs = [volume
                    ? Float([1, 3, 4], [1, .5f, 0, .25f, -.5f, 1, 0, 0, 0, 0, 1, -.25f])
                    : Float([1, 2, 3], [1, .5f, .25f, -.5f, 1, 0])];
                int[] shape = volume ? [1, 1, 2, 3, 5] : [1, 1, 3, 5];
                Keyword("size", f.Tuple(Array.ConvertAll(shape, value => f.Integer(value))));
            }
            else
            {
                int[] shape = volume ? [1, 2, 2, 3, 4] : [1, 2, 3, 4];
                int[] layout = volume ? [1, 2, 2, 9, 3] : [1, 2, 9, 2];
                float[] positions = [-2.5f, 0, .75f, -1.5f, 1, .25f, .875f, .5f, -1, 1.5f, -.25f, 4, -.625f];
                var image = Float(shape, [.. Enumerable.Range(0, volume ? 48 : 24).Select(i => (i % 11 - 5) * .25f)]);
                inputs = [image, Float(layout, [.. Enumerable.Range(0, volume ? 108 : 36).Select(i => positions[i % positions.Length])])];
                if (highLevel)
                {
                    Keyword("mode", f.String(mode switch { 0 => "bilinear", 1 => "nearest", _ => "bicubic" }));
                    Keyword("padding_mode", f.String(padding switch { 0 => "zeros", 1 => "border", _ => "reflection" }));
                }
                else
                {
                    Keyword("interpolation_mode", f.Integer(mode));
                    Keyword("padding_mode", f.Integer(padding));
                }
            }

            var native = f.Own(Api.PyObject_Call(function, f.Tuple([.. inputs.Select(i => codec.Write(i))]), kwargs));
            int budget = 1 << 20;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            var step = dispatcher.Read(f, "call_function", function, f.Tuple(symbols.AsSpan(0, inputs.Length)), kwargs, slots);
            string operation = name switch { "grid_sample" => "grid_sampler", "affine_grid" => "affine_grid_generator", _ => name };
            if (step.Call?.Name != operation) throw new InvalidDataException("Wrong sampling opcode.");
            var actual = executor.Execute(new(calls++, inputs.Length, [step], [inputs.Length]), inputs, default).Single();
            if (expected.Type != actual.Type || !expected.Shape.AsSpan().SequenceEqual(actual.Shape) ||
                expected.Data.Length != actual.Data.Length) throw new InvalidDataException("Sampling layout mismatch.");
            var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
            var result = MemoryMarshal.Cast<byte, float>(actual.Data);
            for (int i = 0; i < reference.Length; i++)
            {
                maximum = Math.Max(maximum, Math.Abs(reference[i] - result[i]));
                if (!(maximum <= 2e-5f))
                    throw new InvalidDataException($"{name} volume {volume} align {aligned} {mode}/{padding} at {i}: " +
                        $"expected {reference[i]:R}, received {result[i]:R}.");
            }
            elements += result.Length;

            void Keyword(string key, nint value)
            {
                if (Api.PyDict_SetItemString(kwargs, key, value) != 0) throw Frame.Failed();
            }
        }
    }
}
