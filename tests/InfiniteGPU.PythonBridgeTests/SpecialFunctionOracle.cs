using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SpecialFunctionOracle
{
    internal const int Count = 72;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var builtins = scope.Import("builtins");
        var dispatcher = new AtenDispatcher(scope, torch, aten, builtins);
        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        var x = scope.Invoke(graph, "placeholder", scope.String("x"));
        var y = scope.Invoke(graph, "placeholder", scope.String("y"));
        var slots = new Dictionary<nint, int> { [x] = 0, [y] = 1 };
        int calls = 0, values = 0;
        var discrepancies = new List<string>();
        double error = 0;
        double besselRelative = 0;
        int besselValues = 0;
        foreach (var id in AtenOperations.Signatures.OrderBy(i => i.Name, StringComparer.Ordinal)
            .ThenBy(i => i.Overload, StringComparer.Ordinal))
        {
            var schema = AtenOperations.Resolve(id.Name, id.Overload)!;
            if (!schema.WritesState && schema.Name is ("div" or "divide") && schema.Overload is ("Tensor_mode" or "Scalar_mode"))
            {
                Compare(schema, "floor");
                Compare(schema, "trunc");
                continue;
            }
            if (!schema.WritesState && schema.Name is ("floor_divide" or "remainder")) Compare(schema, operators: true);
            // ObjectiveFixture compares both the result and the log-sigmoid buffer.
            if (schema is { Name: "log_sigmoid_forward", Overload: "", Outputs.Length: 2 } &&
                TupleWriteOracle.IncludesObjective(schema)) continue;
            if (schema.WritesState || AtenOperations.IsMap(schema) ||
                AtenOperations.Kind(schema) is not (>= OperationKind.Deg2Rad and <= OperationKind.XLog1PY or
                    OperationKind.InverseErf or OperationKind.NormalQuantile or OperationKind.Entropy or
                    OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 or
                    OperationKind.BesselI0 or OperationKind.BesselI1 or OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1 or
                    OperationKind.Erfc or OperationKind.Erfcx or OperationKind.NormalCdf or OperationKind.LogNormalCdf or
                    OperationKind.IsFinite or OperationKind.NotEqual or >= OperationKind.LogAddExp and <= OperationKind.FMax or
                    OperationKind.Remainder or OperationKind.FloorDivide) &&
                schema.Name is not ("fix" or "isposinf" or "isneginf")) continue;
            try { Compare(schema); }
            catch (Exception ex) { throw new InvalidDataException($"Mismatch for {schema.Signature}.", ex); }
        }
        if (calls != Count) throw new InvalidDataException($"Unexpected special function count {calls}.");
        if (discrepancies.Count > 0) throw new InvalidDataException(string.Join(Environment.NewLine, discrepancies.Take(16)));
        Console.Error.WriteLine(FormattableString.Invariant(
            $"PASS {calls} functional ATen special calls, {values} values against native PyTorch including NaN and infinity, {besselValues} Bessel values with highest relative error {besselRelative:G5} (scale floor 1e-31), other functions highest finite absolute error {error:G5}."));

        void Compare(LibrarySchema schema, string? rounding = null, bool operators = false)
        {
            using var f = new Frame();
            var function = operators ? f.Attr(f.Import("operator"), schema.Name == "floor_divide" ? "floordiv" : "mod")
                : f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var codec = new Tensors(f, torch);
            var edge = Tensor([float.NegativeInfinity, -10, -2, -1, -.999f, -.5f, -1e-8f, 0,
                1e-8f, 1e-6f, .25f, .75f, 1, 1.5f, float.PositiveInfinity, float.NaN]);
            var factor = Tensor([1, 0, 0, 1, -2, .5f, -.75f, 0, 1, .5f, 2, 0, 1, -.25f, -1, 0]);
            bool division = rounding != null || schema.Name is "floor_divide" or "remainder";
            bool dense = division || AtenOperations.Kind(schema) is >= OperationKind.LogAddExp and <= OperationKind.FMax;
            if (dense)
            {
                float inf = float.PositiveInfinity, nan = float.NaN;
                edge = Tensor([-inf, -inf, -inf, -inf, inf, inf, inf, inf,
                    nan, nan, nan, nan, 0, -0f, 0, -0f, 1e30f, -1e30f, 1e-25f, -1e-25f,
                    1e-8f, -1e-8f, 16, -16, 1.5f, -1.5f, -2, 4, .75f, .75f, 0, 0]);
                factor = Tensor([-inf, inf, nan, 0, inf, -inf, nan, 0,
                    nan, inf, -inf, -1, -0f, 0, 0, -0f, 1e30f, -1e30f, 1e-25f, -1e-25f,
                    -1e-8f, 1e-8f, 0, 0, -1, 1, 3, 5, .75f, -.25f, nan, 1e-8f]);
            }
            if (division)
            {
                float inf = float.PositiveInfinity, nan = float.NaN;
                edge = Tensor([2, -2, 2, -2, .1f, -.1f, .1f, -.1f,
                    1, -1, 1, -1, 0f, -0f, 0f, -0f,
                    inf, -inf, inf, -inf, 1, -1, 0, inf, 3, 5, 2, 7, .125f, -2f, .75f, -.75f]);
                factor = Tensor([7, -7, -7, 7, 1, -1, -1, 1,
                    -0f, 0f, 0f, -0f, 1, -1, 0f, 0f,
                    -1, 2, 4, -3, inf, -inf, nan, inf, -4, 17, -4, -14, 1e-8f, 1e-8f, 3f, -3f]);
            }
            if (AtenOperations.Kind(schema) is OperationKind.Erfc or OperationKind.Erfcx or OperationKind.NormalCdf
                or OperationKind.LogNormalCdf)
                edge = Tensor([float.NegativeInfinity, -100, -30, -10, -9, -8, -7, -6,
                    -5, -4, -2, -1, -.5f, -.25f, -1e-5f, -0f, 0, 1e-5f, .25f, .5f, 1, 2, 4, 5,
                    6, 7, 8, 9, 10, 100, float.PositiveInfinity, float.NaN]);
            if (AtenOperations.Kind(schema) is OperationKind.BesselI0 or OperationKind.BesselI1 or
                OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1)
                edge = Tensor([float.NegativeInfinity, -float.MaxValue, -100, -89, -88, -60, -10, -9,
                    -8, -7, -4, -1, -.5f, -.25f, -1e-10f, -0f, 0, 1e-10f, .5f, 1,
                    7, MathF.BitDecrement(8), 8, MathF.BitIncrement(8), 9, 60, 88, 89,
                    100, float.MaxValue, float.PositiveInfinity, float.NaN]);
            if (AtenOperations.Kind(schema) is OperationKind.BesselK0 or OperationKind.BesselK1 or
                OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1)
                edge = Tensor([float.NegativeInfinity, -float.MaxValue, -100, -1, -1e-10f, -0f, 0,
                    1e-30f, 1e-15f, 1e-7f, 1e-3f, .01f, .25f, .5f, .75f, MathF.BitDecrement(1), 1,
                    MathF.BitIncrement(1), 1.25f, 1.75f, 2, 4, 8, 24, 50, 80, 90, 100, 1e10f, float.MaxValue,
                    float.PositiveInfinity, float.NaN]);
            if (AtenOperations.Kind(schema) is OperationKind.InverseErf or OperationKind.NormalQuantile or OperationKind.Entropy)
                edge = Tensor([float.NegativeInfinity, -float.MaxValue, -1.5f, -1, MathF.BitIncrement(-1), -.875f,
                    -.75f, -.125f, -1e-30f, -0f, 0, float.Epsilon, 1e-39f, 1e-30f, 1e-15f, 1e-8f,
                    .01f, .125f, .25f, MathF.BitDecrement(.5f), .5f, MathF.BitIncrement(.5f), MathF.BitDecrement(.75f),
                    .75f, MathF.BitIncrement(.75f), .875f, MathF.BitDecrement(1), 1, 1.25f, float.MaxValue,
                    float.PositiveInfinity, float.NaN]);
            bool binary = schema.Inputs.Length == 2;
            FxTensor[] data = binary ? [factor, edge] : [edge];
            nint scalar = f.Invoke(builtins, "float", f.String("0.75"));
            nint[] Args(bool fx)
            {
                var first = fx ? x : codec.Write(data[0]);
                if (binary) return [first, fx ? y : codec.Write(data[1])];
                if (schema.Attributes is [{ Name: "self" }]) return [scalar, first];
                if (rounding != null || schema.Attributes is [{ Name: "other" }]) return [first, scalar];
                return [first];
            }
            int budget = 2048;
            var kwargs = f.Own(Api.PyDict_New());
            nint native;
            if (rounding != null)
            {
                var mode = f.String(rounding);
                var args = Args(false);
                native = f.CallNamed(function, args[0], ("other", args[1]), ("rounding_mode", mode));
                if (Api.PyDict_SetItemString(kwargs, "rounding_mode", mode) != 0) throw Frame.Failed();
            }
            else native = f.Call(function, Args(false));
            var reference = codec.Read(native, ref budget);
            var step = dispatcher.Read(f, "call_function", function, f.Tuple(Args(true)), kwargs, slots);
            if (step.Call?.Name != schema.Name || step.Call.Overload != schema.Overload)
                throw new InvalidDataException("A different ATen overload was bound.");
            var output = executor.Execute(new(calls++, data.Length, [step], [data.Length]), data, default).Single();
            if (!output.Shape.SequenceEqual(reference.Shape) || output.Type != reference.Type)
                throw new InvalidDataException("Unexpected dtype or extent.");
            if (reference.Type == FxElementType.Bool)
            {
                if (!output.Data.AsSpan().SequenceEqual(reference.Data)) throw new InvalidDataException("Predicate mismatch.");
                values += output.Data.Length;
                return;
            }
            var expected = MemoryMarshal.Cast<byte, float>(reference.Data);
            var actual = MemoryMarshal.Cast<byte, float>(output.Data);
            bool bessel = AtenOperations.Kind(schema) is OperationKind.BesselK0 or OperationKind.BesselK1 or
                OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 or OperationKind.BesselI0 or OperationKind.BesselI1 or
                OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1;
            if (bessel) besselValues += expected.Length;
            for (int i = 0; i < expected.Length; ++i)
            {
                values++;
                if (dense && expected[i] == 0f && actual[i] == 0f &&
                    BitConverter.SingleToInt32Bits(expected[i]) != BitConverter.SingleToInt32Bits(actual[i]))
                    discrepancies.Add($"{schema.Name} at {i}, expected {expected[i]}, received {actual[i]}.");
                if (expected[i].Equals(actual[i])) continue;
                double delta = Math.Abs(expected[i] - actual[i]);
                double limit = AtenOperations.Kind(schema) is OperationKind.Log1P or OperationKind.ExpM1 or OperationKind.XLog1PY or OperationKind.Hypot
                    ? 2e-6 * Math.Abs(expected[i]) : 2e-6 * (1 + Math.Abs(expected[i]));
                if (bessel || AtenOperations.Kind(schema) is OperationKind.Erfc or OperationKind.Erfcx or OperationKind.LogNormalCdf or
                    OperationKind.InverseErf or OperationKind.NormalQuantile or OperationKind.Entropy)
                    limit = Math.Max(2e-37, 2e-6 * Math.Abs(expected[i]));
                if (schema.Name == "special_log_ndtr" && delta > limit)
                {
                    // PyTorch rounds the argument to erfc in FP32 before the exponential.
                    // Check each side against its own FP64 oracle at the original tolerance.
                    float x0 = MemoryMarshal.Cast<byte, float>(edge.Data)[i];
                    static double Tail(double z)
                    {
                        double tail = .5 * Runtime.ScalarMath.Evaluate(ScalarFunction.Erfc, [new ScalarValue(z)]).First.Real;
                        // At x >= 4, tail < 3.2e-5. The omitted cubic term is below 1.1e-14.
                        return -tail * (1 + tail * .5);
                    }
                    if (x0 >= 4 && float.IsFinite(x0) &&
                        Math.Abs(expected[i] - Tail(x0 * .7071067811865475f)) <= limit &&
                        Math.Abs(actual[i] - Tail(x0 / Math.Sqrt(2))) <= limit)
                    {
                        Console.Error.WriteLine($"Verified log_ndtr({x0}) with FP32 and FP64 argument rounding, Δ = {delta:G5}.");
                        error = Math.Max(error, delta);
                        continue;
                    }
                }
                if (division || !double.IsFinite(delta) || delta > limit)
                    discrepancies.Add($"{schema.Name} at {i}, expected {expected[i]}, received {actual[i]}.");
                if (bessel) besselRelative = Math.Max(besselRelative, delta / Math.Max(1e-31, Math.Abs(expected[i])));
                else error = Math.Max(error, delta);
            }
        }

        static FxTensor Tensor(ReadOnlySpan<float> data) =>
            new(FxElementType.Float32, [data.Length / 8, 8], MemoryMarshal.AsBytes(data).ToArray());
    }
}
