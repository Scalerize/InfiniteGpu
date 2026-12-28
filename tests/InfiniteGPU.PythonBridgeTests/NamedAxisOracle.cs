using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class NamedAxisOracle
{
    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        foreach (var signature in AtenOperations.DimensionSignatures.OrderBy(x => x.Name, StringComparer.Ordinal)
                     .ThenBy(x => x.Overload, StringComparer.Ordinal))
        {
            var schema = AtenOperations.Resolve(signature.Name, signature.Overload) ?? throw new InvalidDataException();
            proof.Verify(schema, () => Check(proof, schema));
        }
        proof.Complete(nameof(NamedAxisOracle));
        Console.WriteLine($"PASS {proof.CasesRun} named-axis contracts.");
    }

    private static void Check(SignatureEvidence proof, LibrarySchema schema)
    {
        if (AtenOperations.PositionalSchema(schema with { }) != null)
            throw new InvalidDataException("A forged schema matched a named overload.");
        var args = Parameters(schema);
        var source = new DimensionNames(["N", "C"], [2, 3]);
        if (schema.Name is "size" or "stride")
        {
            var position = DimensionBinding.Resolve(schema, source, args);
            var view = new TensorMetadata(new(ScalarType.Float32, [2, 3]), [3, 1], 0);
            var property = AtenOperations.PropertyKind(position.Positional) ?? throw new InvalidDataException();
            var axis = ((AtenInteger)position.Arguments.Values.Single()).Value;
            var result = view.Read(property, axis);
            if (axis != 1 || result.Scalar.Integer != (schema.Name == "size" ? 3 : 1)) throw new InvalidDataException();
            proof.Property(schema, [view], result);
            return;
        }

        var runtime = proof.For(schema);
        if (schema.Name is "_sparse_softmax" or "_sparse_log_softmax")
        {
            var position = DimensionBinding.Resolve(schema, source, args);
            if (position.Arguments.Values is not [AtenInteger { Name: "dim", Value: 1 }] ||
                !position.Result.Labels.SequenceEqual(source.Labels))
                throw new InvalidDataException("The private COO projection changed its axis.");
            SparseMatrixOracle.Exercise(runtime, position.Positional);
            return;
        }
        var inputs = Inputs(schema);
        var expected = Expected(schema.Overload == "dimname_value" ? "scatter_value" : schema.Name);
        var region = Program(schema, args, inputs, expected);
        var outputs = new FxRegionExecutor(runtime, default, 32 * 1024).Execute(region, inputs, default);
        if (outputs.Count != expected.Length) throw new InvalidDataException("Named output count changed.");
        for (int i = 0; i < outputs.Count; ++i) Equal(expected[i], outputs[i]);
    }

    private static FxRegion Program(LibrarySchema schema, AtenArguments args, FxTensor[] inputs, FxTensor[] expected)
    {
        var dimensions = new FxDimensions();
        var steps = new List<FxStep>();
        int n = inputs.Length;
        var source = new DimensionNames(schema.Name == "refine_names" ? ["N", null] : ["N", "C"],
            [.. inputs[0].Shape]);
        dimensions.Remember(0, source);
        if (schema.Name is "cat" or "concat" or "concatenate")
            dimensions.Remember(1, new(["N", "C"], [2, 1]));
        if (schema.Name == "align_tensors") dimensions.Remember(1, new(["C"], [3]));
        if (schema.Name == "align_as") dimensions.Remember(1, new(["C", "T", "N"], [3, 1, 2]));

        int Add(string name, string overload, int[] operands, params AtenArgument[] attributes)
        {
            steps.Add(new(FxOp.Aten, operands.FirstOrDefault(-1),
                Call: new(name, overload, operands, new(attributes))));
            return n + steps.Count - 1;
        }
        int Clone(int slot) => Add("clone", "", [slot]);
        var slots = schema.Name switch
        {
            "empty" => [],
            "align_as" => [0, 1],
            _ => Enumerable.Range(0, n).ToArray()
        };

        int[] results;
        if (schema.Name is "align_tensors" or "align_to" or "align_as")
        {
            results = dimensions.Align(new(schema.Name, schema.Overload, slots, args), n, steps);
        }
        else
        {
            int destinations = schema.Inputs.Count(input => input.Out);
            if (schema.WritesState && destinations == 0)
            {
                slots[0] = Clone(0);
                dimensions.Remember(slots[0], source);
            }
            if (destinations > 0)
            {
                var buffers = new int[destinations];
                for (int i = 0; i < destinations; ++i)
                {
                    var value = expected[i];
                    var size = new AtenIntegers("size", [.. value.Shape]);
                    var axis = new AtenIntegers("dim", [1]);
                    buffers[i] = schema.Name switch
                    {
                        "cat" or "concat" or "concatenate" => Add("cat", "", slots, new AtenInteger("dim", 1)),
                        "index_select" or "gather" => Add("narrow_copy", "",
                            [0], new AtenInteger("dim", 1), new AtenInteger("start", 0), new AtenInteger("length", 2)),
                        "all" or "any" => Add("all", "dim", [0], new AtenInteger("dim", 1)),
                        "mean" or "sum" or "std" or "var" or "prod" or "norm" or "logsumexp" =>
                            Add("nansum", "", [0], axis),
                        _ when destinations == 2 && value.Type == FxElementType.Int64 =>
                            Add("new_zeros", "", [0], size, new AtenType("dtype", ScalarType.Int64)),
                        _ when destinations == 2 => Add("new_zeros", "", [0], size),
                        _ => Clone(0)
                    };
                }
                slots = [.. slots, .. buffers];
            }

            var step = new FxStep(FxOp.Aten, slots.FirstOrDefault(-1),
                Call: new(schema.Name, schema.Overload, slots, args));
            if (FxDimensions.Named(step) != schema) throw new InvalidDataException("Named dispatch was bypassed.");
            var bound = dimensions.Bind(step, schema, out var output);
            if (bound.Call == null || bound.Call.Arguments.Values.Any(a => a is AtenDimensionList || a is AtenText) ||
                !ReferenceEquals(bound.Call.Resolve(), AtenOperations.PositionalSchema(schema)))
                throw new InvalidDataException("A label escaped to the execution backend.");
            int first = n + steps.Count;
            if (schema.Name == "unbind") steps.AddRange(bound.PartitionResults(expected.Length));
            else steps.AddRange(bound.TupleResults() ?? [bound]);
            if (schema.Name == "empty")
            {
                // Allocation results may only be read after a complete private write.
                first = Add("clone", "out", [0, first]);
            }
            dimensions.Remember(first, output, expected.Length);
            results = [.. Enumerable.Range(first, expected.Length)];
        }
        var names = dimensions.Outputs(results) ?? throw new InvalidDataException("Missing output labels.");
        for (int i = 0; i < results.Length; ++i)
        {
            if (names[i] is not { } labels || !labels.Labels.SequenceEqual(ExpectedNames(schema.Name)) ||
                !labels.Shape.IsEmpty && !labels.Shape.SequenceEqual(expected[i].Shape.Select(x => (long)x)))
                throw new InvalidDataException("Incorrect output names or extents.");
            results[i] = schema.Name == "squeeze_"
                ? Add("clone", "", [results[i]], new AtenText("memory_format", "contiguous_format"))
                : Clone(results[i]);
        }
        return new(0, n, steps, results);
    }

    private static void Equal(FxTensor expected, FxTensor actual)
    {
        if (actual.Type != expected.Type || !actual.Shape.AsSpan().SequenceEqual(expected.Shape) ||
            actual.Data.Length != expected.Data.Length) throw new InvalidDataException("Incorrect named tensor shape or type.");
        if (actual.Data.AsSpan().SequenceEqual(expected.Data)) return;
        if (actual.Type != FxElementType.Float32) throw new InvalidDataException("Incorrect integer or bool result.");
        var a = MemoryMarshal.Cast<byte, float>(actual.Data);
        var b = MemoryMarshal.Cast<byte, float>(expected.Data);
        for (int i = 0; i < a.Length; ++i)
            if (!float.IsFinite(a[i]) || MathF.Abs(a[i] - b[i]) > 1e-5f * (1 + MathF.Abs(b[i])))
                throw new InvalidDataException($"Named element {i} was {a[i]}, expected {b[i]}.");
    }
}
