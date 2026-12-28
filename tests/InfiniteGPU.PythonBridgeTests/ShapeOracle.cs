using System.Runtime.InteropServices;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Compare native ATen shape semantics to the exact FX overload across the broker.</summary>
internal static class ShapeOracle
{
    internal const int Count = 124;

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
        var placeholder = scope.Invoke(graph, "placeholder", scope.String("x"));
        var slots = new Dictionary<nint, int> { [placeholder] = 0 };
        int calls = 0, elements = 0, determinants = 0;
        float maximumError = 0;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { "det", "linalg_det" })
        {
            Check(name, [2, 2]);
            Check(name, [2, 2, 2]);
        }
        foreach (var name in new[] { "matrix_power", "linalg_matrix_power" })
            foreach (int exponent in new[] { 0, 1, 3, 5 })
                Check(name, [2, 2, 2], new AtenInteger("n", exponent));
        Check("ravel", [2, 3]);
        Check("atleast_1d", []);
        Check("atleast_2d", [3]);
        Check("atleast_3d", []);
        Check("atleast_3d", [3]);
        Check("detach_copy", [2, 3]);
        Check("lift_fresh_copy", [2, 3]);
        Check("atleast_3d", [2, 3]);
        Check("_unsafe_view", [2, 3], new AtenIntegers("size", [3, -1]));
        foreach (var name in new[] { "as_strided", "as_strided_copy", "_reshape_alias", "_reshape_alias_copy" })
            Check(name, [2, 3], new AtenIntegers("size", [3, 2]), new AtenIntegers("stride", [2, 1]));
        Check("broadcast_to", [1, 3], new AtenIntegers("size", [2, 4, 3]));
        Check("repeat", [2, 3], new AtenIntegers("repeats", [3, 1, 1]));
        Check("repeat", [2, 3], new AtenIntegers("repeats", [3, 2]));
        Check("tile", [2, 3], new AtenIntegers("dims", [2]));
        foreach (var name in new[] { "tril", "triu" })
            foreach (int diagonal in new[] { -3, -1, 0, 2, 5 })
                Check(name, [2, 3, 5], new AtenInteger("diagonal", diagonal));
        Check("cumsum", [2, 3, 5], new AtenInteger("dim", -2));
        Check("cumsum", [2, 4], new AtenInteger("dim", -1));
        Check("cumprod", [2, 3, 5], new AtenInteger("dim", -2));
        Check("cumprod", [2, 4], new AtenInteger("dim", -1));
        Check("tile", [2, 3], new AtenIntegers("dims", [3, 1, 2]));
        Check("repeat_interleave", [2, 3], new AtenInteger("repeats", 3));
        Check("repeat_interleave", [2, 3], new AtenInteger("repeats", 3), new AtenInteger("dim", 0));
        Check("repeat_interleave", [2, 3, 4], new AtenInteger("repeats", 2),
            new AtenInteger("dim", -2), new AtenInteger("output_size", 6));
        Check("tile", [1, 3], new AtenIntegers("dims", [2, 1]));
        Check("tile", [3, 1], new AtenIntegers("dims", [2]));
        Check("repeat_interleave", [2, 1], new AtenInteger("repeats", 3), new AtenInteger("dim", -1),
            new AtenInteger("output_size", 3));
        foreach (var name in new[] { "slice", "slice_copy" })
            Check(name, [2, 3, 4], new AtenInteger("dim", -1), new AtenInteger("start", -3),
                new AtenInteger("end", 12), new AtenInteger("step", 2));
        foreach (var name in new[] { "narrow", "narrow_copy" })
            Check(name, [2, 3, 4], new AtenInteger("dim", -2), new AtenInteger("start", -2),
                new AtenInteger("length", 2));
        foreach (var name in new[] { "select", "select_copy" })
            Check(name, [2, 3, 4], new AtenInteger("dim", 1), new AtenInteger("index", -1));
        Check("flip", [2, 3, 4], new AtenIntegers("dims", [-1, 0]));
        Check("fliplr", [2, 3, 4]);
        Check("flipud", [2, 3, 4]);
        Check("pixel_shuffle", [2, 8, 3, 5], new AtenInteger("upscale_factor", 2));
        Check("pixel_shuffle", [18, 2, 3], new AtenInteger("upscale_factor", 3));
        Check("pixel_unshuffle", [2, 2, 6, 10], new AtenInteger("downscale_factor", 2));
        Check("pixel_unshuffle", [2, 1, 3, 6, 9], new AtenInteger("downscale_factor", 3));
        Check("channel_shuffle", [2, 6, 2, 3], new AtenInteger("groups", 2));
        Check("native_channel_shuffle", [2, 6, 5], new AtenInteger("groups", 3));
        Compare("pixel_shuffle", [2, 8, 3, 5], true, new AtenInteger("upscale_factor", 2));
        Compare("pixel_unshuffle", [2, 2, 6, 10], true, new AtenInteger("downscale_factor", 2));
        Compare("channel_shuffle", [2, 6, 2, 3], true, new AtenInteger("groups", 2));
        var borders = new AtenIntegers("pad", [1, 2, 1, 0]);
        string[] modes = ["reflect", "replicate", "circular", "constant"];
        for (int i = 0; i < modes.Length; i++)
        {
            Check("_pad_enum", [1, 2, 3, 5], borders, new AtenInteger("mode", i));
            Check("pad", [1, 2, 3, 5], borders, new AtenText("mode", modes[i]));
            Compare("pad", [1, 2, 3, 5], true, borders, new AtenText("mode", modes[i]));
        }
        Check("_pad_circular", [2, 3, 5], borders);
        Check("constant_pad_nd", [2, 3, 5], new AtenIntegers("pad", [-2, 3, 1, -1]), new AtenNumber("value", -.375));
        foreach (var prefix in new[] { "reflection_pad", "replication_pad" })
        {
            Check(prefix + "1d", [2, 3], new AtenIntegers("padding", [1, 2]));
            Check(prefix + "2d", [2, 3, 4], new AtenIntegers("padding", [2, 1, 1, 0]));
            Check(prefix + "3d", [1, 2, 2, 3, 4], new AtenIntegers("padding", [1, 0, 0, 1, 1, 1]));
        }
        foreach (bool exact in new[] { false, true })
        {
            for (int d = 1; d <= 3; d++)
            {
                int[] input = d switch { 1 => [1, 2, 5], 2 => [1, 2, 3, 5], _ => [1, 2, 2, 3, 5] };
                long[] output = d switch { 1 => [20], 2 => [6, 20], _ => [4, 6, 10] };
                string op = exact ? $"_upsample_nearest_exact{d}d" : $"upsample_nearest{d}d";
                Check(op, input, new AtenIntegers("output_size", output));
                Check(op, input, new AtenIntegers("output_size", output), new AtenNone("scale_factors"));
                Compare(op, input, true, new AtenIntegers("size", output),
                    new AtenText("mode", exact ? "nearest-exact" : "nearest"));
            }
        }
        foreach (bool alignCorners in new[] { false, true })
        for (int d = 1; d <= 3; d++)
        {
            string mode = d switch { 1 => "linear", 2 => "bilinear", _ => "trilinear" };
            string name = $"upsample_{mode}{d}d";
            int[] input = d switch { 1 => [1, 2, 5], 2 => [1, 2, 3, 5], _ => [1, 2, 2, 3, 5] };
            long[] output = Array.ConvertAll(input[2..], n => alignCorners ? 2L * n - 1 : 2L * n);
            var aligned = new AtenFlag("align_corners", alignCorners);
            Check(name, input, new AtenIntegers("output_size", output), aligned);
            Check(name, input, new AtenIntegers("output_size", output), aligned, new AtenNone("scale_factors"));
            Compare(name, input, true, new AtenIntegers("size", output), new AtenText("mode", mode), aligned);
        }
        if (names.Count != 64 || calls != Count) throw new InvalidDataException("Incomplete shape coverage.");
        Console.Error.WriteLine($"PASS {names.Count} ATen shape signatures, {calls} IPC calls, " +
            $"{elements - determinants} exact values and {determinants} determinants (max error {maximumError:R}) against native PyTorch.");

        void Check(string name, int[] shape, params AtenArgument[] arguments) =>
            Compare(name, shape, false, arguments);

        void Compare(string name, int[] shape, bool functional, params AtenArgument[] arguments)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            string overload = name switch
            {
                "repeat_interleave" => "self_int",
                "slice" or "slice_copy" => "Tensor",
                "select" or "select_copy" => "int",
                _ => ""
            };
            bool interpolate = functional && name.Contains("upsample_", StringComparison.Ordinal);
            if (interpolate || arguments.Any(a => a.Name == "scale_factors")) overload = "vec";
            var function = functional ? f.Attr(f.Attr(f.Attr(torch, "nn"), "functional"), interpolate ? "interpolate" : name) :
                f.Attr(f.Attr(aten, name), overload == "" ? "default" : overload);
            int size = shape.Aggregate(1, (a, b) => checked(a * b));
            float[] values = [.. Enumerable.Range(0, size).Select(i => (i - 3) * .75f)];
            if (name is "det" or "linalg_det" or "matrix_power" or "linalg_matrix_power")
                values = size == 4 ? [2, -1, 1, 2] : [2, -1, 1, 2, 4, 6, 2, 1];
            if (name == "cumsum" && size == 8) values = [16_777_216, 1, -16_777_216, 2, -16_777_216, -1, 16_777_216, 3];
            if (name == "cumprod" && size == 8) values = [1.1f, 1.7f, -.3f, 4, .000001f, 1.003f, 1.1f, -.3f];
            var input = new FxTensor(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
            var kwargs = f.Own(Api.PyDict_New());
            var keywords = new List<(string, nint)>();
            foreach (var argument in arguments)
            {
                var value = argument switch
                {
                    AtenInteger scalar => f.Integer(checked((int)scalar.Value)),
                    AtenNumber scalar => f.Invoke(f.Import("builtins"), "float",
                        f.String(scalar.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))),
                    AtenFlag flag => f.Boolean(flag.Value),
                    AtenText text => f.String(text.Value),
                    AtenNone => f.Attr(f.Import("builtins"), "None"),
                    AtenIntegers list => f.Tuple(Array.ConvertAll(list.Values, x => f.Integer(checked((int)x)))),
                    _ => throw new InvalidDataException("Unexpected shape attribute.")
                };
                keywords.Add((argument.Name, value));
                if (Api.PyDict_SetItemString(kwargs, argument.Name, value) != 0) throw Frame.Failed();
            }
            Console.Error.WriteLine($"Checking {(functional ? "functional" : "aten")}.{name} on [{string.Join(',', shape)}].");
            var native = f.CallNamed(function, codec.Write(input), [.. keywords]);
            int budget = 4096;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            var step = dispatcher.Read(f, "call_function", function, f.Tuple([placeholder]), kwargs, slots);
            if (step.Call?.Name != name || step.Call.Overload != overload) throw new InvalidDataException(name);
            // Copies own their storage. An aliased view may not cross the IPC boundary.
            FxStep copy = new(FxOp.Aten, 1, Call: new("clone", "", [1], new()));
            var actual = executor.Execute(new(calls++, 1, [step, copy], [2]), [input], default).Single();
            if (expected.Type != actual.Type || !expected.Shape.AsSpan().SequenceEqual(actual.Shape) ||
                expected.Data.Length != actual.Data.Length)
                throw new InvalidDataException($"ATen type or shape mismatch for {name}.");
            if (name is "det" or "linalg_det")
            {
                // Both kernels factor the same two matrices, but batched LU can
                // round differently from the single-matrix kernel in FP32.
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var result = MemoryMarshal.Cast<byte, float>(actual.Data);
                if (reference.Length != size / 4) throw new InvalidDataException("Incorrect determinant count.");
                for (int i = 0; i < reference.Length; i++)
                {
                    float determinant = i == 0 ? 5 : -8;
                    float error = Math.Max(Math.Abs(reference[i] - determinant), Math.Abs(result[i] - determinant));
                    if (!(error <= 2e-6f))
                        throw new InvalidDataException($"Incorrect determinant at {i}: native={reference[i]:R}, IPC={result[i]:R}.");
                    maximumError = Math.Max(maximumError, error);
                }
                determinants += reference.Length;
            }
            else if (!expected.Data.AsSpan().SequenceEqual(actual.Data))
                throw new InvalidDataException($"ATen value mismatch for {name}.");
            elements += actual.Data.Length / sizeof(float);
            names.Add(name + "." + overload);
        }
    }
}
