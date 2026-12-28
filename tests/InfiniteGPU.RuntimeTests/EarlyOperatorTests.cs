using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class EarlyOperatorTests
{
    internal static bool IsEarlier(LibrarySchema schema) =>
        schema.Since < OnnxOperations.MinimumOpset &&
        !ReferenceEquals(schema, LibrarySchemas.Standard.Onnx(new("", schema.Name, OnnxOperations.MinimumOpset)));

    private sealed record Example(NodeProto Node, TensorSpec[] Specs, byte[][] Values, float[] Result, bool Logical);

    private static PortableOperation? Bind(Example test, long version)
    {
        var shape = test.Specs[0].Dimensions;
        TensorProto? count = null, axis = null;
        if (test.Node.OpType == "Tile")
        {
            count = new() { Name = "count", DataType = (int)ScalarType.Int64, Int64Data = { 2 } };
            axis = new() { Name = "axis", DataType = (int)ScalarType.Int64, Int64Data = { 1 } };
        }
        return OnnxOperations.Normalize(test.Node, version, shape.Length, count, inputShape: shape.AsSpan(), tileAxis: axis);
    }

    internal static void Verify(LibrarySchema schema, OperationKind kind)
    {
        var test = Sample(schema);
        var source = test.Node;
        schema.CheckCall(source.Input, source.Output, source.Attribute.Select(a => a.Name));
        long version = schema.Since!.Value;
        var copy = source.Clone();
        var operation = Bind(test, version);
        Assert.True(operation?.Kind == kind, $"Unbound {schema.Name}@{version}");
        Assert.True(operation.Accepts(test.Specs.Length));
        Assert.Equal(copy, source);
        source.Attribute.Add(new AttributeProto { Name = "unrecognized", Type = Attr.Int, I = 1 });
        Assert.Null(Bind(test, version));
    }

    [Fact]
    public void EarlierModelRevisionsMatchIndependentResults()
    {
        int count = 0;
        var proof = new SignatureEvidence();
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.Kind(schema) == null || !IsEarlier(schema)) continue;
            proof.Verify(schema, () =>
            {
                var test = Sample(schema);
                var operation = Bind(test, schema.Since!.Value);
                Assert.NotNull(operation);
                var region = new Region(test.Specs, [new(operation, [.. Enumerable.Range(0, test.Specs.Length)])],
                    [test.Specs.Length], 1 << 20);
                var bytes = Assert.Single(proof.For(schema).Execute(region, test.Values, default, default).Tensors);
                float[] actual = test.Logical
                    ? bytes.Select(value => (float)value).ToArray()
                    : MemoryMarshal.Cast<byte, float>(bytes).ToArray();
                Assert.Equal(test.Result.Length, actual.Length);
                for (int i = 0; i < actual.Length; ++i)
                    Assert.True(Math.Abs(test.Result[i] - actual[i]) < 2e-6f,
                        $"Mismatch at index {i}: expected {test.Result[i]}, obtained {actual[i]}.");
            });
            count++;
        }
        Assert.Equal(58, count);
        proof.Complete(nameof(EarlyOperatorTests));
    }

    private static Example Sample(LibrarySchema schema)
    {
        var node = new NodeProto { OpType = schema.Name, Output = { "y" } };
        var specs = new List<TensorSpec>();
        var data = new List<byte[]>();
        bool logical = false;
        float[] result;
        float[] x = [-.5f, .25f, .5f, 1f];
        switch (schema.Name)
        {
            case "Split":
                Add([2, 2], x);
                node.Output.Add("other");
                Integer("axis", 1);
                Vector("split", [1, 1]);
                result = [x[0], x[2]];
                break;
            case "Tile":
                Add([2, 2], x);
                node.Input.Add("count");
                node.Input.Add("axis");
                result = [x[0], x[1], x[0], x[1], x[2], x[3], x[2], x[3]];
                break;
            case "Upsample":
                Add([1, 1, 2, 2], x);
                Number("height_scale", 1);
                Number("width_scale", 2);
                result = [x[0], x[0], x[1], x[1], x[2], x[2], x[3], x[3]];
                break;
            case "GRU" or "RNN" or "LSTM":
                int gates = schema.Name == "GRU" ? 3 : schema.Name == "RNN" ? 1 : 4;
                Add([1, 1, 1], [.25f]);
                Add([1, gates, 1], Enumerable.Repeat(1f, gates).ToArray());
                Add([1, gates, 1], new float[gates]);
                Integer("output_sequence", 1);
                Integer("hidden_size", 1);
                node.Output.Add("last");
                float gate = Sigmoid(.25f);
                float candidate = MathF.Tanh(.25f);
                result = [schema.Name switch
                {
                    "RNN" => candidate,
                    "GRU" => (1 - gate) * candidate,
                    _ => gate * MathF.Tanh(gate * candidate)
                }];
                break;
            case "Cast":
                Add([4], x);
                node.Attribute.Add(new AttributeProto() { Name = "to", Type = Attr.String, S = ByteString.CopyFromUtf8("BOOL") });
                logical = true;
                result = [1, 1, 1, 1];
                break;
            case "And" or "Equal" or "Or" or "Xor":
                Flag([0, 0, 1, 1]);
                Flag([0, 1, 0, 1]);
                logical = true;
                result = schema.Name switch
                {
                    "Equal" => [1, 0, 0, 1],
                    "And" => [0, 0, 0, 1],
                    "Or" => [0, 1, 1, 1],
                    _ => [0, 1, 1, 0]
                };
                break;
            case "Gemm":
                Add([2, 2], x);
                Add([2, 1], [1, 2]);
                Add([1], [.25f]);
                Integer("broadcast", 1);
                result = [.25f, 2.75f];
                break;
            case "Pad":
                Add([2, 2], x);
                Vector("paddings", [0, 1, 0, 1]);
                result = [0, -.5f, .25f, 0, 0, .5f, 1, 0];
                break;
            case "Concat":
                Add([2, 2], x);
                Add([2, 1], [3, 5]);
                result = [-.5f, .25f, 3, .5f, 1, 5];
                break;
            case "Reshape":
                Add([2, 2], x);
                Vector("shape", [4]);
                result = x;
                break;
            case "AveragePool" or "GlobalLpPool" or "LpPool":
                Add([1, 1, 2, 2], x);
                if (schema.Name != "GlobalLpPool") Vector("kernel_shape", [2, 2]);
                if (schema.Name == "AveragePool") result = [x.Average()];
                else
                {
                    Number("p", 2);
                    result = [MathF.Sqrt(x.Sum(v => v * v))];
                }
                break;
            case "BatchNormalization":
                Add([1, 1, 2, 2], x);
                Add([1], [2]);
                Add([1], [.5f]);
                Add([1], [.25f]);
                Add([1], [2]);
                if (schema.Since == 1) Vector("consumed_inputs", [0, 0, 0, 0, 0]);
                Integer("is_test", 1);
                result = x.Select(v => .5f + 2 * (v - .25f) / MathF.Sqrt(2 + 1e-5f)).ToArray();
                break;
            case "InstanceNormalization":
                Add([1, 1, 2, 2], x);
                Add([1], [2]);
                Add([1], [.5f]);
                float mean = x.Average();
                float variance = x.Average(v => (v - mean) * (v - mean));
                result = x.Select(v => .5f + 2 * (v - mean) / MathF.Sqrt(variance + 1e-5f)).ToArray();
                break;
            default:
                if (schema.Name is "Sqrt" or "Log") x[0] = 2;
                Add([2, 2], x);
                if (schema.Inputs.Length == 2 || schema.Inputs[0].Option == "variadic")
                    Add([2, 2], [2, 2, 2, 2]);
                if (schema.Name == "Dropout") Integer("is_test", 1);
                if (schema.Name == "Clip") { Number("min", -.25f); Number("max", .5f); }
                logical = schema.Name is "Less" or "Greater";
                result = x.Select(v => Expected(schema.Name, v)).ToArray();
                break;
        }
        return new(node, [.. specs], [.. data], result, logical);

        void Add(long[] dimensions, float[] values)
        {
            node.Input.Add($"x{specs.Count}");
            specs.Add(new(ScalarType.Float32, dimensions));
            data.Add(MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        }
        void Flag(byte[] values)
        {
            node.Input.Add($"x{specs.Count}");
            specs.Add(new(ScalarType.Bool, [4]));
            data.Add(values);
        }
        void Integer(string name, long value) => node.Attribute.Add(new AttributeProto() { Name = name, Type = Attr.Int, I = value });
        void Number(string name, float value) => node.Attribute.Add(new AttributeProto() { Name = name, Type = Attr.Float, F = value });
        void Vector(string name, long[] values) => node.Attribute.Add(new AttributeProto() { Name = name, Type = Attr.Ints, Ints = { values } });
    }

    private static float Sigmoid(float value) => 1 / (1 + MathF.Exp(-value));
    private static float Expected(string name, float x) => name switch
    {
        "Abs" => Math.Abs(x),
        "Add" or "Sum" => x + 2,
        "Sub" => x - 2,
        "Mul" => 2 * x,
        "Div" => x / 2,
        "Pow" => x * x,
        "Mean" => (x + 2) / 2,
        "Max" => Math.Max(x, 2),
        "Min" => Math.Min(x, 2),
        "Greater" => x > 2 ? 1 : 0,
        "Less" => x < 2 ? 1 : 0,
        "Clip" => Math.Clamp(x, -.25f, .5f),
        "Ceil" => MathF.Ceiling(x),
        "Floor" => MathF.Floor(x),
        "Exp" => MathF.Exp(x),
        "Log" => MathF.Log(x),
        "Neg" => -x,
        "Reciprocal" => 1 / x,
        "Sqrt" => MathF.Sqrt(x),
        "Tanh" => MathF.Tanh(x),
        "Relu" => Math.Max(0, x),
        "PRelu" => x < 0 ? 2 * x : x,
        "LeakyRelu" => x < 0 ? .01f * x : x,
        "Elu" => x < 0 ? MathF.Exp(x) - 1 : x,
        "Selu" => 1.0507f * (x < 0 ? 1.6732f * (MathF.Exp(x) - 1) : x),
        "Sigmoid" => Sigmoid(x),
        "HardSigmoid" => Math.Clamp(.2f * x + .5f, 0, 1),
        "Dropout" => x,
        _ => throw new InvalidDataException($"Missing independent result for {name}.")
    };

    [Fact]
    public void EarlierBroadcastAndTrainingEffectsAreNotSilentlyEnabled()
    {
        var add = new NodeProto { OpType = "Add", Input = { "x", "bias" }, Output = { "y" } };
        var source = Assert.IsType<TensorOperation>(OnnxOperations.Normalize(add, 6, 2));
        Assert.True(source.RequireEqualShapes);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(source,
            [new(ScalarType.Float32, [2, 3]), new(ScalarType.Float32, [3])]));
        add.Attribute.Add(new AttributeProto { Name = "broadcast", Type = Attr.Int, I = 1 });
        Assert.Null(OnnxOperations.Normalize(add, 6, 2));
        var drop = new NodeProto { OpType = "Dropout", Input = { "x" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(drop, 6, 2));
        drop.Attribute.Add(new AttributeProto { Name = "is_test", Type = Attr.Int, I = 0 });
        Assert.Null(OnnxOperations.Normalize(drop, 6, 2));
        drop.Attribute[0].I = 1;
        Assert.IsType<InactiveDropout>(OnnxOperations.Normalize(drop, 6, 2));
        drop.Output.Add("mask");
        Assert.Null(OnnxOperations.Normalize(drop, 6, 2));
        var relu = new NodeProto { OpType = "Relu", Input = { "x" }, Output = { "y" } };
        relu.Attribute.Add(new AttributeProto { Name = "consumed_inputs", Type = Attr.Ints, Ints = { 1 } });
        Assert.Null(OnnxOperations.Normalize(relu, 1, 2));
    }
}
