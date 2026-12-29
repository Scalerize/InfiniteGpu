using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Compare the selected overload on real ATen tensors in the container with its FX
/// replacement across the pipe. Only the installed operators and synthetic inputs are used.</summary>
internal static class WriteOracle
{
    internal const int ExpectedCount = 157;
    internal const int OutputCount = 212;
    // Both bias states for all ten convolution kernels and both transposition modes on the generic pair.
    internal const int OutputCalls = OutputCount + 10 + 4;

    internal static void Run(string runtime, string model, bool outputs = false)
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
        var left = scope.Invoke(graph, "placeholder", scope.String("temporary"));
        var right = scope.Invoke(graph, "placeholder", scope.String("operand"));
        var third = scope.Invoke(graph, "placeholder", scope.String("third"));
        var target = scope.Invoke(graph, "placeholder", scope.String("output"));
        int count = 0, calls = 0, specialized = 0;
        double error = 0;
        foreach (var id in AtenOperations.Signatures.OrderBy(i => i.Name, StringComparer.Ordinal)
            .ThenBy(i => i.Overload, StringComparer.Ordinal))
        {
            var schema = AtenOperations.Resolve(id.Name, id.Overload)!;
            if (!schema.WritesState || AtenOperations.IsMap(schema) || schema.Inputs[^1].Out != outputs) continue;
            // These have their own source, shape or storage checks in AtenChecks.
            // Count the routed signatures as well as the ones compared here.
            if (schema.Name is "_copy_from" or "_copy_from_and_resize" or "_resize_output" or "_resize_output_" ||
                AtenOperations.Kind(schema) is OperationKind.SobolSequence or OperationKind.CounterRandom or
                    OperationKind.ReduceXor || AtenOperations.IsDiagnostic(schema) ||
                DenseAttentionOracle.Includes(schema) || FeatureOracle.Supports(schema) ||
                AtenOperations.IsDenseAllocation(schema))
            {
                ++specialized;
                continue;
            }
            if (MatrixOracle.Includes(schema) || MatrixOracle.IncludesQuantized(schema)) continue;
            if (MatrixOracle.RequiresPrivateProgram(schema)) continue;
            if (SparseMatrixOracle.Includes(schema)) continue;
            if (SpatialVariantOracle.Matches(schema)) continue;
            if (AtenOperations.IsRandomActivation(schema.Name)) continue;
            if (AtenOperations.IsBatchWrapper(schema)) continue;
            if (AtenOperations.IsOptimizer(schema) || AtenOperations.IsScaling(schema)) continue;
            if (AtenOperations.IsShapeWrite(schema)) continue;
            if (AtenOperations.IsScanHelper(schema)) continue;
            if (AtenOperations.IsHistogramGrid(schema)) continue;
            if (ExplicitProductOracle.Includes(schema)) continue;
            if (AtenOperations.IsStorageReset(schema)) continue;
            if (AtenOperations.IsPrivateStorage(schema)) continue;
            if (HostTransferOracle.Includes(schema)) continue;
            if (PrivateMemoryOracle.Includes(schema)) continue;
            // ArithmeticOracle covers each private numerical write with its original arguments.
            if (ArithmeticOracle.Includes(schema) || AtenOperations.IsSample(schema) || AtenOperations.IsInitializer(schema)) continue;
            // Tensor-list destinations need the per-slice shapes and ownership proof in PartitionOracle.
            if (AtenOperations.IsPartition(schema) || TupleWriteOracle.Separate(schema)) continue;
            // Index destinations have their own Int64 oracle, producer and alias checks.
            if (AtenOperations.Kind(schema) is OperationKind.ArgMax or OperationKind.ArgMin) continue;
            if (StatisticsOracle.Matches(AtenOperations.Kind(schema))) continue;
            if (ReductionOutputOracle.Matches(schema)) continue;
            if (MatrixNormOracle.Matches(schema)) continue;
            if (AtenOperations.Kind(schema) is OperationKind.InactiveDropout or OperationKind.BitShift) continue;
            if (AtenOperations.Kind(schema) == OperationKind.OrthogonalPolynomial) continue;
            if (AtenOperations.NeedsDedicatedOutput(schema)) continue;
            if (AtenOperations.Kind(schema) == OperationKind.ScatterElements) continue;
            if (ProductOracle.Includes(schema)) continue;
            if (ReplacementOracle.Includes(schema)) continue;
            if (GluOracle.IncludesAdditional(schema)) continue;
            if (SoftmaxGradientOracle.Includes(schema)) continue;
            if (schema.Outputs.Length > 1) continue; // TupleWriteOracle verifies every destination and alias.
            if (AtenOperations.Kind(schema) is OperationKind objective && SampleLoss.Supports(objective)) continue;
            if (LossOracle.Includes(schema)) continue;
            if (schema.Name == EncoderOracle.Name) continue;
            if (AtenOperations.Kind(schema) is >= OperationKind.ThresholdGradient and <= OperationKind.TanhGeluGradient) continue;
            try
            {
                Compare(schema);
                if (outputs && AtenOperations.Kind(schema) is OperationKind.Conv or OperationKind.ConvTranspose)
                    Compare(schema, omitBias: true);
                if (outputs && schema.Name is "convolution" or "_convolution")
                {
                    Compare(schema, transposed: true);
                    Compare(schema, omitBias: true, transposed: true);
                }
            }
            catch (Exception ex) { throw new InvalidDataException($"Mismatch for {schema.Signature}.", ex); }
            ++count;
        }
        string family = outputs ? "out" : "in-place";
        int expectedSpecialized = outputs
            ? CopyFromOracle.Destinations + OutputResizeOracle.Destinations + XorReductionOracle.Outputs +
                DenseAttentionOracle.Destinations + FeatureOracle.Outputs + DiagnosticOracle.Outputs + DenseAllocationOracle.Outputs
            : SobolOracle.Writes + CounterOracle.Writes + OutputResizeOracle.Writes;
        if (specialized != expectedSpecialized)
            throw new InvalidDataException($"Routed {specialized} specialized {family} signatures, expected {expectedSpecialized}.");
        if (count != (outputs ? OutputCount : ExpectedCount) || calls != (outputs ? OutputCalls : ExpectedCount))
            throw new InvalidDataException($"Unexpected {family} coverage of {count} signatures in {calls} calls.");
        Console.Error.WriteLine(FormattableString.Invariant(
            $"PASS {count} private ATen {family} signatures against PyTorch 2.10 and ORT CPU over IPC, {calls} calls, {calls * 6} values, maximum absolute error {error:G5}."));

        void Compare(LibrarySchema schema, bool omitBias = false, bool transposed = false)
        {
            using var f = new Frame();
            var function = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var kind = AtenOperations.Kind(schema)!.Value;
            bool logic = kind is OperationKind.Not or OperationKind.And or OperationKind.Or or OperationKind.Xor;
            bool scalarFirst = schema.Inputs[0].Position == 1 && schema.Attributes is [{ Name: "self", Position: 0 }];
            var x = logic ? new FxTensor(FxElementType.Bool, [2, 3], [0, 0, 1, 1, 0, 1]) : Floats([2, 3], kind switch
            {
                OperationKind.Acos or OperationKind.Asin or OperationKind.Atanh => [-.96f, -.4f, -.17f, .23f, .58f, .87f],
                OperationKind.Acosh => [1, 1.25f, 2, 2.5f, 3.8f, 5],
                OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 =>
                    [.01f, .125f, .25f, 1, 3.5f, 10],
                OperationKind.BesselI0 or OperationKind.BesselI1 or OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1 =>
                    [-9, -1.5f, 0, 3.5f, 8, 10],
                OperationKind.InverseErf => [-.999f, -.75f, -.125f, 0, .125f, .875f],
                OperationKind.NormalQuantile or OperationKind.Entropy => [.0001f, .125f, .5f, .75f, .99f, .99999f],
                OperationKind.Erfc or OperationKind.Erfcx or OperationKind.NormalCdf or OperationKind.LogNormalCdf =>
                    [-2, -.5f, 0, 1, 3.5f, 6],
                OperationKind.Log1P or OperationKind.ExpM1 => [-.999f, -1e-8f, 0, 1e-8f, .125f, 1.25f],
                OperationKind.XLogY or OperationKind.XLog1PY when scalarFirst => [1e-5f, .125f, .25f, .5f, 1.5f, 2],
                OperationKind.Sinc or OperationKind.XLogY or OperationKind.XLog1PY => [-1, -.25f, 0, 1e-8f, .75f, 1.5f],
                OperationKind.NumericMask => [float.NaN, 1.5f, .75f, .5f, float.NegativeInfinity, float.PositiveInfinity],
                OperationKind.Heaviside => [-1, -0f, .5f, 0, 1.5f, -2],
                OperationKind.Sqrt or OperationKind.Log or OperationKind.Pow or OperationKind.Rsqrt or
                    OperationKind.Log2 or OperationKind.Log10 => [.25f, .4f, .75f, 1, 1.5f, 4],
                _ => [-1.75f, -.4f, .15f, .55f, 1.05f, 2.25f]
            });
            var y = logic || kind == OperationKind.Where ? new FxTensor(FxElementType.Bool, [3], [1, 0, 1])
                : Floats([3], [.5f, 1.5f, .75f]);
            if (schema.Name is "fill" or "fill_") y = Floats([], [-1.125f]);
            var z = kind == OperationKind.Where ? Floats([], [-.625f]) : Floats([2, 1], [.25f, -.75f]);
            bool convolution = kind is OperationKind.Conv or OperationKind.ConvTranspose;
            bool disjoint = outputs && (convolution || kind is OperationKind.MatMul or OperationKind.Gemm);
            int[] kernel = schema.Name.Contains("3d", StringComparison.Ordinal) ? [1, 3, 3] : [3, 3];
            if (convolution)
            {
                x = x with { Shape = kernel.Length == 2 ? [1, 1, 2, 3] : [1, 1, 1, 2, 3] };
                y = Floats([1, 1, .. kernel], [1.5f, .5f, 0, -.75f, 1, .125f, -2, 1.5f, -1]);
                z = Floats([1], [-.25f]);
            }
            if (kind is OperationKind.MatMul or OperationKind.Gemm)
            {
                var weight = Floats([3, 3], [1.5f, .5f, 0, -.75f, 1, .125f, -2, 1.5f, -1]);
                if (kind == OperationKind.MatMul)
                {
                    y = weight;
                    if (schema.Name == "bmm")
                    {
                        x = x with { Shape = [1, 2, 3] };
                        y = y with { Shape = [1, 3, 3] };
                    }
                }
                else if (schema.Name == "linear")
                {
                    y = weight;
                    z = Floats([3], [-.5f, 1.5f, 2]);
                }
                else
                {
                    y = Floats([2, 3], [-1, 3, .25f, 1.5f, 2.5f, -.75f]);
                    z = weight;
                }
            }
            int n = schema.Inputs.Length - (outputs ? 1 : 0) - (omitBias ? 1 : 0);
            var codec = new Tensors(f, torch);
            var source = codec.Write(x);
            var destination = f.Invoke(source, "clone");
            var slots = new Dictionary<nint, int> { [left] = disjoint ? 0 : n, [right] = 1, [third] = 2, [target] = n };
            var native = new List<(string, nint)>();
            var kwargs = f.Own(Api.PyDict_New());
            nint initial = scalarFirst ? (logic ? f.Boolean(true) : Number("0.75")) : disjoint ? source : destination;
            if (scalarFirst) Argument(schema.Inputs[0].Name, destination, left);
            if (n >= 2) Argument(schema.Inputs[1].Name, codec.Write(y), right);
            if (n == 3) Argument(schema.Inputs[2].Name, codec.Write(z), third);
            if (omitBias)
            {
                var none = f.Attr(builtins, "None");
                Argument("bias", none, none);
            }
            if (outputs) Argument(schema.Inputs[^1].Name, destination, disjoint ? target : left);
            foreach (var attribute in schema.Attributes)
            {
                nint value = attribute.Name switch
                {
                    "self" when scalarFirst => 0,
                    "other" or "exponent" when logic => f.Boolean(true),
                    "other" or "exponent" => Number("0.75"),
                    "value" or "weight" => Number("-0.625"),
                    "eps" when kind == OperationKind.Logit => Number("0.125"),
                    "min" or "min_val" => Number("-0.8"),
                    "max" or "max_val" => Number("1.2"),
                    "decimals" => f.Integer(0),
                    "dim" => f.Integer(-1),
                    "half_to_float" => f.Boolean(false),
                    "rounding_mode" => f.String(schema.Name.StartsWith("divide", StringComparison.Ordinal) ? "trunc" : "floor"),
                    "negative_slope" => Number("0.125"),
                    "approximate" => f.String("tanh"),
                    "kernel_size" when convolution => f.Tuple(kernel.Select(f.Integer).ToArray()),
                    "padding" when convolution => f.Tuple(kernel.Select(k => f.Integer(k / 2)).ToArray()),
                    "stride" or "dilation" when convolution => f.Tuple(kernel.Select(_ => f.Integer(1)).ToArray()),
                    "output_padding" when convolution => f.Tuple(kernel.Select(_ => f.Integer(0)).ToArray()),
                    "groups" when convolution => f.Integer(1),
                    "transposed" when convolution => f.Boolean(transposed),
                    "benchmark" or "deterministic" or "cudnn_enabled" or "allow_tf32" when convolution => f.Boolean(false),
                    _ when !attribute.Required => 0,
                    _ => throw new InvalidDataException("Missing reference attribute.")
                };
                if (value != 0) Argument(attribute.Name, value, value);
            }
            var written = f.CallNamed(function, initial, [.. native]);
            int remaining = 128;
            var reference = codec.Read(destination, ref remaining);
            if (!codec.Read(written, ref remaining).Data.AsSpan().SequenceEqual(reference.Data) ||
                !codec.Read(source, ref remaining).Data.AsSpan().SequenceEqual(x.Data))
                throw new InvalidDataException("ATen destination or source changed unexpectedly.");

            var mutation = dispatcher.Read(f, "call_function", function, f.Tuple([scalarFirst ? initial : left]), kwargs, slots);
            if (mutation.Call?.Name != schema.Name || mutation.Call.Overload != schema.Overload)
                throw new InvalidDataException("Wrong dispatch overload.");
            var region = new FxRegion(0, n, [Clone(0), mutation, Clone(n + 1)], [n + 2]);
            var actual = executor.Execute(region, n switch { 1 => [x], 2 => [x, y], _ => [x, y, z] }, default).Single();
            calls++;
            if (actual.Type != reference.Type || !actual.Shape.AsSpan().SequenceEqual(reference.Shape))
                throw new InvalidDataException("Output layout mismatch.");
            if (logic || kind == OperationKind.NumericMask)
            {
                if (!actual.Data.AsSpan().SequenceEqual(reference.Data)) throw new InvalidDataException("Predicate mismatch.");
                return;
            }
            var expected = MemoryMarshal.Cast<byte, float>(reference.Data);
            var observed = MemoryMarshal.Cast<byte, float>(actual.Data);
            for (int i = 0; i < expected.Length; ++i)
            {
                double delta = Math.Abs(expected[i] - observed[i]);
                if (!(delta <= 2e-5 + 2e-5 * Math.Abs(expected[i]))) throw new InvalidDataException("FP32 mismatch.");
                error = Math.Max(error, delta);
            }

            void Argument(string key, nint value, nint placeholder)
            {
                native.Add((key, value));
                if (Api.PyDict_SetItemString(kwargs, key, placeholder) != 0) throw Frame.Failed();
            }
            nint Number(string value) => f.Invoke(builtins, "float", f.String(value));
        }
    }

    private static FxTensor Floats(int[] shape, ReadOnlySpan<float> values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values).ToArray());
    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
}
