using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.TrainingTests;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PackedRowTests
{
    private static AttributeProto Axis(int axis) =>
        new() { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = axis };

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "normalize")]
    [InlineData(true, "normalize")]
    [InlineData(false, "interleave")]
    [InlineData(true, "interleave")]
    [InlineData(false, "fixed")]
    [InlineData(true, "fixed")]
    public void PreserveContiguousRowsInsidePackedProjections(bool heads, string? invalid)
    {
        const int rows = 7, groups = 3, width = 4;
        var model = Model();
        var graph = model.Graph;
        int[] dimensions = heads ? [rows, groups, 5, width] : [rows, groups, width];
        object[] layout = ["batch", .. dimensions[1..].Cast<object>()];
        graph.Input.Add(Tensor("x", 1, layout));
        graph.Output.Add(Tensor("y", 1, layout));
        string input = "x";
        if (invalid == "interleave")
        {
            var swap = Op("Transpose", [input], "interleaved");
            swap.Attribute.Add(new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { 1, 0, Enumerable.Range(2, dimensions.Length - 2).Select(i => (long)i) } });
            graph.Node.Add(swap);
            input = "interleaved";
        }

        if (heads)
        {
            graph.Initializer.Add(new TensorProto { Name = "flat", DataType = 7, Dims = { 3 }, Int64Data = { -1, 5, width } });
            graph.Node.Add(Op("Reshape", [input, "flat"], "tokens"));
            var transpose = Op("Transpose", ["tokens"], "keys");
            transpose.Attribute.Add(new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { 0, 2, 1 } });
            graph.Node.Add(transpose);
            graph.Node.Add(Op("MatMul", ["tokens", "keys"], "scores"));
        }
        else
        {
            var flatten = Op("Flatten", [input], "tokens");
            flatten.Attribute.Add(Axis(2));
            graph.Node.Add(flatten);
            graph.Initializer.Add(new TensorProto { Name = "w", DataType = 1, Dims = { width, width },
                FloatData = { Enumerable.Range(0, width * width).Select(i => i * .023f) } });
            graph.Node.Add(Op("Gemm", ["tokens", "w"], "scores"));
        }
        int depth = invalid == "fixed" ? rows * groups : 1;
        graph.Initializer.Add(new TensorProto { Name = "bias", DataType = 1,
            Dims = { depth, 1, Enumerable.Repeat(1L, heads ? 1 : 0) },
            FloatData = { Enumerable.Range(1, depth).Select(i => i * .01f) } });
        graph.Node.Add(Op("Add", ["bias", "scores"], "biased"));
        var softmax = Op("Softmax", ["biased"], heads ? "probabilities" : "result");
        softmax.Attribute.Add(Axis(invalid == "normalize" ? 0 : -1));
        graph.Node.Add(softmax);
        if (heads)
        {
            graph.Node.Add(Op("MatMul", ["probabilities", "tokens"], "result"));
            graph.Node.Add(Op("Shape", ["x"], "shape"));
        }
        else graph.Initializer.Add(new TensorProto { Name = "shape", DataType = 7, Dims = { 3 },
            Int64Data = { -1, groups, width } });
        graph.Node.Add(Op("Reshape", ["result", "shape"], "y"));

        var source = model.ToByteArray();
        var data = Enumerable.Range(0, dimensions.Aggregate((a, b) => a * b))
            .Select(i => ((i * 13) % 17 - 8) * .125f).ToArray();
        NamedOnnxValue[] inputs = [Input("x", data, dimensions)];
        if (invalid != null)
        {
            Assert.Throws<NotSupportedException>(() => Compiler.Compile(source, inputs, 1 << 20, 2, microBatchCount: 3));
            return;
        }
        Compare(source, inputs, "y", Inference.Run(source, inputs)["y"].AsTensor<float>().ToArray());
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("paired-transformers")]
    public void DynamicForwardAndDerivativeUseTheSameRowRule(string sample)
    {
        var fixture = new SgdFixture(Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample));
        var model = ModelProto.Parser.ParseFrom(fixture.Graph);
        var graph = model.Graph;
        const string output = "logits";
        var live = new HashSet<string>(StringComparer.Ordinal) { output };
        static void Remove<T>(IList<T> rows, Func<T, bool> exclude)
        {
            for (int i = rows.Count - 1; i >= 0; i--)
                if (exclude(rows[i])) rows.RemoveAt(i);
        }
        // Keep the original decomposed projection and attention shapes while
        // removing all consumers of the output (target, loss and backward pass).
        for (int i = graph.Node.Count - 1; i >= 0; i--)
            if (graph.Node[i].Output.Any(live.Contains)) live.UnionWith(graph.Node[i].Input);
            else graph.Node.RemoveAt(i);
        var initializers = graph.Initializer.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Remove(graph.Output, port => port.Name != output);
        Remove(graph.Input, port => !live.Contains(port.Name) || initializers.Contains(port.Name));
        Remove(graph.ValueInfo, port => !live.Contains(port.Name));
        Remove(graph.Initializer, port => !live.Contains(port.Name));
        Assert.Contains(graph.ValueInfo, t => t.Type?.TensorType?.Shape?.Dim.Any(d => d.DimParam == "3*batch") == true);
        Assert.Contains(graph.ValueInfo, t => t.Type?.TensorType?.Shape?.Dim.Any(d => d.DimParam == "5*batch") == true);
        var names = graph.Input.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        Compare(model.ToByteArray(), fixture.Inputs.Where(i => names.Contains(i.Name)).ToArray(), output,
            fixture.Expected[output]);
    }

    private static void Compare(byte[] model, NamedOnnxValue[] inputs, string output, float[] expected)
    {
        var stages = Compiler.Compile(model, inputs, 1 << 24, 2, microBatchCount: 3);
        var joined = new List<float>();
        for (int batch = 0; batch < 3; batch++)
        {
            var values = InferenceTensors.Slice(inputs, batch, 3).ToArray();
            joined.AddRange(Inference.Compare(model, stages, values)[output].AsTensor<float>());
        }
        Assert.Equal(expected.Length, joined.Count);
        for (int i = 0; i < expected.Length; i++)
            Assert.InRange(Math.Abs(joined[i] - expected[i]), 0, 1e-5);
    }
}
