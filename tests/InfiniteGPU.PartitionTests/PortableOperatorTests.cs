using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PortableOperatorTests
{
    private static AttributeProto Number(string name, long value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecurrentRowsRetainBothDirectionsLengthsAndInitialStates(bool history)
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, "batch", 4, 1));
        graph.Input.Add(Tensor("lengths", 6, "batch"));
        graph.Input.Add(Tensor("initial", 1, "batch", 2, 1));
        graph.Initializer.Add(new TensorProto { Name = "w", DataType = 1, Dims = { 2, 1, 1 }, FloatData = { 1, .5f } });
        graph.Initializer.Add(new TensorProto { Name = "r", DataType = 1, Dims = { 2, 1, 1 }, FloatData = { .25f, -.25f } });
        var rnn = Op("RNN", ["data", "w", "r", "", "lengths", "initial"], history ? "series" : "", "last");
        rnn.Attribute.Add(Number("hidden_size", 1));
        rnn.Attribute.Add(Number("layout", 1));
        rnn.Attribute.Add(new AttributeProto { Name = "direction", Type = AttributeProto.Types.AttributeType.String,
            S = ByteString.CopyFromUtf8("bidirectional") });
        graph.Node.Add(rnn);
        if (history) graph.Output.Add(Tensor("series", 1, "batch", 4, 2, 1));
        graph.Output.Add(Tensor("last", 1, "batch", 2, 1));

        float[] x = [-.1f, 1, 9, 8, .4f, -.8f, 1, .6f, -1, .6f, .8f, 7];
        int[] lengths = [2, 4, 3];
        float[] h = [1, 0, -.2f, .1f, 0, .6f];
        NamedOnnxValue[] data = [Input("data", x, 3, 4, 1), Input("lengths", lengths, 3), Input("initial", h, 3, 2, 1)];
        var (actual, stages) = Evaluate(model, data);
        Assert.Equal(2, stages);
        var final = actual["last"].AsTensor<float>();
        for (int b = 0; b < lengths.Length; b++)
            for (int d = 0; d < 2; d++)
            {
                float state = h[2 * b + d];
                for (int i = 0; i < lengths[b]; i++)
                {
                    int t = d == 0 ? i : lengths[b] - 1 - i;
                    state = MathF.Tanh(x[b * 4 + t] * (d == 0 ? 1 : .5f) + state * (d == 0 ? .25f : -.25f));
                    if (history) Assert.InRange(Math.Abs(actual["series"].AsTensor<float>()[b, t, d, 0] - state), 0, 1e-5f);
                }
                Assert.InRange(Math.Abs(final[b, d, 0] - state), 0, 1e-5f);
            }

        // A state baked for all three rows cannot be substituted for an individually sliced state.
        graph.Input.RemoveAt(2);
        graph.Initializer.Add(new TensorProto { Name = "initial", DataType = 1, Dims = { 3, 2, 1 }, FloatData = { h } });
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), data[..2], 1 << 20, 2, microBatchCount: 2));
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(2, 5)]
    public void LpNormalizationKeepsSignsAndMapsEmptyVectorsToZero(int p, int divisor)
    {
        var model = Model();
        model.OpsetImport[0].Version = 22;
        model.Graph.Input.Add(Tensor("x", 1, "batch", 2));
        model.Graph.Output.Add(Tensor("y", 1, "batch", 2));
        var op = Op("LpNormalization", ["x"], "y");
        op.Attribute.Add(Number("p", p));
        model.Graph.Node.Add(op);
        NamedOnnxValue[] data = [Input("x", new float[] { 0, 0, -3, 4, 0, -1 }, 3, 2)];
        var (actual, _) = Evaluate(model, data);
        float[] expected = [0, 0, -3f / divisor, 4f / divisor, 0, -1];
        Assert.Equal(expected, actual["y"].AsTensor<float>().ToArray());
        op.Attribute.Add(Number("axis", 0));
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), data, 1 << 20, 2, microBatchCount: 2));
        op.Attribute[0].I = 3;
        Assert.Throws<InvalidDataException>(() => Compiler.Compile(model.ToByteArray(), data, 1 << 20, 1));
    }

    [Theory]
    [InlineData("linear", true)]
    [InlineData("linear", false)]
    [InlineData("circular", true)]
    public void CacheWritesFollowEachRowAcrossTheEndOfTheSequence(string mode, bool positioned)
    {
        var model = Model();
        model.OpsetImport[0].Version = 24;
        var graph = model.Graph;
        graph.Input.Add(Tensor("cache", 1, "batch", 2, 5, 3));
        graph.Input.Add(Tensor("update", 1, "batch", 2, 2, 3));
        if (positioned) graph.Input.Add(Tensor("positions", 7, "batch"));
        graph.Output.Add(Tensor("next", 1, "batch", 2, 5, 3));
        var op = Op("TensorScatter", positioned ? ["cache", "update", "positions"] : ["cache", "update"], "next");
        op.Attribute.Add(new AttributeProto { Name = "mode", Type = AttributeProto.Types.AttributeType.String,
            S = ByteString.CopyFromUtf8(mode) });
        graph.Node.Add(op);
        long[] indices = mode == "circular" ? [4L, 5, long.MaxValue] : positioned ? [1L, 2, 3] : [0L, 0, 0];
        float[] cache = Enumerable.Range(1, 90).Select(i => -(float)i).ToArray();
        float[] values = Enumerable.Range(1, 36).Select(i => (float)i).ToArray();
        NamedOnnxValue[] data = [Input("cache", cache, 3, 2, 5, 3), Input("update", values, 3, 2, 2, 3)];
        if (positioned) data = [.. data, Input("positions", indices, 3)];
        var stages = Compiler.Compile(model.ToByteArray(), data, 1 << 20, 2, microBatchCount: 2);
        Assert.Equal(2, stages.Count);
        Assert.Contains(stages.SelectMany(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node),
            n => n.OpType == "ScatterElements");
        // The shipping runtime accepts the imported opset. Keep its version intact.
        var (actual, _) = Evaluate(model, data);
        float[] expected = (float[])cache.Clone();
        for (int i = 0; i < values.Length; i++)
        {
            int b = i / 12;
            int dest = (int)((indices[b] % 5 + i / 3 % 2) % 5);
            expected[i / 6 * 15 + dest * 3 + i % 3] = values[i];
        }
        Assert.Equal(expected, actual["next"].AsTensor<float>().ToArray());
        if (mode == "linear" && positioned)
        {
            var executable = PortableKernels.Lower(model, default).ToByteArray();
            foreach (long invalid in new long[] { -1, 4, long.MaxValue })
            {
                data[2] = Input("positions", new long[] { 0, invalid, 3 }, 3);
                Assert.Throws<OnnxRuntimeException>(() => Inference.Run(executable, data));
            }
        }
        op.Attribute.Add(Number("axis", 0));
        Assert.Throws<InvalidDataException>(() => PortableKernels.Lower(model, default));
    }

    private static (Dictionary<string, NamedOnnxValue> Results, int Count) Evaluate(ModelProto model, NamedOnnxValue[] data)
    {
        byte[] source = model.ToByteArray();
        var lowered = PortableKernels.Lower(model, default);
        Assert.Equal(source, model.ToByteArray());
        Assert.Same(lowered, PortableKernels.Lower(lowered, default));
        var admission = new ExecutionAdmission(source, 1 << 20, 1 << 20, default);
        Assert.Equal(lowered.ToByteArray(), admission.Executable);
        long peak = admission.Verify(data, default);
        if (model.Graph.Node.Any(op => op.OpType == "RNN"))
        {
            // The common RNN program is optional. Losing one byte must evict it while
            // retaining a feasible native execution. The mandatory graph has its own strict limit.
            var program = Assert.IsType<byte[]>(admission.CommonModel);
            var native = new ExecutionAdmission(source, peak - 1, 1 << 20, default);
            long required = native.Verify(data, default);
            Assert.Null(native.CommonModel);
            Assert.True(required <= peak - program.Length);
            Assert.Equal(admission.Executable, native.Executable);
            var common = Inference.Run(program, data);
            var baseline = Inference.Run(native.Executable, data);
            Assert.Equal(baseline.Keys, common.Keys);
            foreach (var (key, tensor) in baseline)
                Assert.Equal(tensor.AsTensor<float>().ToArray(), common[key].AsTensor<float>().ToArray());
            peak = required;
        }
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(source, peak - 1, 1 << 20, default).Verify(data, default));
        var full = Inference.Run(admission.Executable, data);
        admission.VerifyOutputs(full.Values.Select(v => InferenceTensors.Copy(v, 1 << 20)).ToArray());
        var stages = Compiler.Compile(source, data, 1 << 20, 2, microBatchCount: 2);
        var parts = Enumerable.Range(0, 2).Select(i =>
            Inference.Compare(admission.Executable, stages, InferenceTensors.Slice(data, i, 2).ToArray())).ToArray();
        foreach (var (name, tensor) in full)
            Assert.Equal(tensor.AsTensor<float>().ToArray(), parts.SelectMany(p => p[name].AsTensor<float>()).ToArray());
        return (full, stages.Count);
    }
}
