using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PortableAttentionTests
{
    private const int Rows = 5, Queries = 3, Keys = 7, Heads = 2, Width = 4;
    private const int Budget = 1 << 20;

    [Theory]
    [InlineData(false, false, 0, 3)]
    [InlineData(false, true, 0, 3)]
    [InlineData(true, false, 0, 1)]
    [InlineData(false, false, 9, 3)]
    [InlineData(false, true, 9, 3)]
    [InlineData(true, true, 9, 1)]
    [InlineData(false, false, 1, 1)]
    [InlineData(true, true, 1, 3)]
    public void VariableExternalCacheUsesEveryRowsOwnLength(bool flat, bool causal, int maskType, int mode)
    {
        var model = Model("cache");
        model.OpsetImport[0].Version = 24;
        var graph = model.Graph;
        List<NamedOnnxValue> inputs = [];
        void Matrix(string name, int count, bool values)
        {
            int[] dimensions = flat ? [count, Heads * Width] : [Heads, count, Width];
            graph.Input.Add(Tensor(name, 1, ["batch", .. dimensions.Cast<object>()]));
            var data = new float[Rows * Heads * count * Width];
            if (values)
            {
                for (int b = 0; b < Rows; b++)
                for (int h = 0; h < Heads; h++)
                for (int j = 0; j < count; j++)
                for (int d = 0; d < Width; d++)
                {
                    int item = flat ? j * Heads + h : h * count + j;
                    data[(b * Heads * count + item) * Width + d] = 100 * b + 10 * h + j + d;
                }
            }
            inputs.Add(Input(name, data, [Rows, .. dimensions]));
        }
        Matrix("q", Queries, false);
        Matrix("k", Keys, false);
        Matrix("v", Keys, true);
        const int valid = 5;
        long[] lengths = [1, 4, valid, 0, 3];
        bool Visible(int b, int i, int j) => maskType == 0 || !(b == 1 && i == 2 || j == 1);
        if (maskType != 0)
        {
            graph.Input.Add(Tensor("mask", maskType, "batch", 1, Queries, valid));
            var allow = Enumerable.Range(0, Rows * Queries * valid)
                .Select(n => Visible(n / valid / Queries, n / valid % Queries, n % valid)).ToArray();
            int[] dimensions = [Rows, 1, Queries, valid];
            inputs.Add(maskType == 9 ? Input("mask", allow, dimensions) :
                Input("mask", allow.Select(v => v ? 0f : float.NegativeInfinity).ToArray(), dimensions));
        }
        graph.Input.Add(Tensor("lengths", 7, "batch"));
        inputs.Add(Input("lengths", lengths, Rows));
        var op = Op("Attention", ["q", "k", "v", maskType == 0 ? "" : "mask", "", "", "lengths"], "y", "", "", "scores");
        op.Attribute.Add(OnnxExpression.Integer("is_causal", causal ? 1 : 0));
        op.Attribute.Add(OnnxExpression.Integer("qk_matmul_output_mode", mode));
        if (flat)
        {
            op.Attribute.Add(OnnxExpression.Integer("q_num_heads", Heads));
            op.Attribute.Add(OnnxExpression.Integer("kv_num_heads", Heads));
        }
        graph.Node.Add(op);
        graph.Output.Add(flat ? Tensor("y", 1, "batch", Queries, Heads * Width) : Tensor("y", 1, "batch", Heads, Queries, Width));
        graph.Output.Add(Tensor("scores", 1, "batch", Heads, Queries, Keys));

        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default);
        long peak = admission.Verify(inputs, default);
        var expanded = ModelProto.Parser.ParseFrom(admission.Executable);
        Assert.Same(expanded, PortableKernels.Lower(expanded, default));
        Assert.Equal(source, model.ToByteArray());
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(source, peak - 1, Budget, default).Verify(inputs, default));
        var result = Inference.Run(admission.Executable, inputs.ToArray());
        admission.VerifyOutputs(result.Values.Select(t => InferenceTensors.Copy(t, Budget)).ToArray());
        var y = result["y"].AsTensor<float>();
        var scores = result["scores"].AsTensor<float>();

        // Q and K are zero. Uniform attention averages the selected V rows.
        // Count and evaluate those rows independently of the ONNX implementation.
        for (int b = 0; b < Rows; b++)
        for (int h = 0; h < Heads; h++)
        for (int i = 0; i < Queries; i++)
        {
            int limit = (int)lengths[b] - (causal ? Queries - i - 1 : 0);
            var active = Enumerable.Range(0, Keys).Where(j => j < limit && Visible(b, i, j)).ToArray();
            for (int j = 0; j < Keys; ++j)
            {
                float expected = mode == 1 ? active.Contains(j) ? 0 : float.NegativeInfinity :
                    active.Contains(j) ? 1f / active.Length : 0f;
                Assert.Equal(expected, scores[b, h, i, j], 6);
            }
            for (int d = 0; d < Width; d++)
            {
                float expected = active.Length == 0 ? 0f : 100 * b + 10 * h + d + (float)active.Average();
                float actual = flat ? y[b, i, h * Width + d] : y[b, h, i, d];
                Assert.InRange(Math.Abs(expected - actual), 0f, 6e-5f);
            }
        }
        var stages = Compiler.Compile(source, inputs.ToArray(), Budget, 2, microBatchCount: 2);
        Assert.Equal(2, stages.Count);
        for (int i = 0; i < 2; i++)
            Inference.Compare(admission.Executable, stages, InferenceTensors.Slice(inputs.ToArray(), i, 2).ToArray());
    }

    [Fact]
    public void CroppingAndFillingDifferentExamplesCannotMasqueradeAsRowIndependent()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 1));
        graph.Initializer.Add(new TensorProto { Name = "pads", DataType = 7, Dims = { 4 }, Int64Data = { -1, 0, 1, 0 } });
        graph.Node.Add(Op("Pad", ["x", "pads"], "shifted"));
        graph.Node.Add(Op("Relu", ["shifted"], "y"));
        graph.Output.Add(Tensor("y", 1, "batch", 1));
        NamedOnnxValue[] data = [Input("x", new float[] { 1, 2, 3, 4, 5 }, Rows, 1)];
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), data, Budget, 2, microBatchCount: 2));
    }
}
