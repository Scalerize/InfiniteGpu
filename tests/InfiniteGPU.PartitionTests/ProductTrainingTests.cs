using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ProductTrainingTests
{
    [Theory]
    [InlineData(true, true, 1, false)]
    [InlineData(true, false, 1, false)]
    [InlineData(false, true, 1, false)]
    [InlineData(true, false, 3, true)]
    [InlineData(false, true, 3, false)]
    [InlineData(false, false, 3, false)]
    [InlineData(false, false, 3, true)]
    public void MatMulGradientsRespectVectorPromotionAndBatchReduction(
        bool leftVector, bool rightVector, int batches, bool weightBatch)
    {
        const int depth = 4;
        int rows = leftVector ? 1 : 2;
        int columns = rightVector ? 1 : 3;
        bool batched = batches > 1;
        int[] left = leftVector ? [depth] : batched && !weightBatch ? [batches, rows, depth] : [rows, depth];
        int[] right = rightVector ? [depth] : weightBatch ? [batches, depth, columns] : [depth, columns];
        var output = new List<int>();
        if (batched) output.Add(batches);
        if (!leftVector) output.Add(rows);
        if (!rightVector) output.Add(columns);
        var x = Values(left.Aggregate(1, (a, b) => a * b), 3);
        var w = Values(right.Aggregate(1, (a, b) => a * b), 5);
        var target = Values(batches * rows * columns, 7);
        var model = Model("products");
        var graph = model.Graph;
        graph.Input.Add(Tensor("signal", 1, left.Cast<object>().ToArray()));
        graph.Initializer.Add(new TensorProto { Name = "weight", DataType = 1,
            Dims = { right.Select(n => (long)n) }, FloatData = { w } });
        graph.Node.Add(Op("MatMul", ["signal", "weight"], "prediction"));
        graph.Output.Add(Tensor("prediction", 1, output.Cast<object>().ToArray()));

        var program = OnnxDifferentiation.Derive(model.ToByteArray(), new("mse", "prediction", "target"),
            ["weight"], ["signal"], "test"u8, 1 << 20, default);
        var artifacts = SgdCompiler.Compile(program.Graph, program.Manifest, 1 << 20, default);
        var manifest = CaptureManifest.Verify(artifacts.Attach(program.Manifest), program.Graph);
        manifest.TrainingArtifacts!.Verify(manifest, artifacts.Training, artifacts.Optimizer, artifacts.Checkpoint);

        var dx = new double[x.Length];
        var dw = new double[w.Length];
        var y = new double[target.Length];
        for (int batch = 0; batch < batches; ++batch)
        for (int row = 0; row < rows; ++row)
        for (int col = 0; col < columns; ++col)
        {
            int index = (batch * rows + row) * columns + col;
            int a = ((weightBatch ? 0 : batch) * rows + row) * depth;
            int b = (weightBatch ? batch : 0) * depth * columns + col;
            for (int k = 0; k < depth; ++k)
                y[index] += (double)x[a + k] * w[b + k * columns];
            double dy = 2 * (y[index] - target[index]) / y.Length;
            for (int k = 0; k < depth; ++k)
            {
                dx[a + k] += dy * w[b + k * columns];
                dw[b + k * columns] += dy * x[a + k];
            }
        }

        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(program.Graph, options);
        using var results = session.Run([Input("signal", x, left), Input("target", target, output.ToArray())]);
        Compare("prediction", y, output.ToArray());
        Compare("gradient0", dw, right);
        Compare("inputGradient0", dx, left);

        void Compare(string name, double[] expected, int[] shape)
        {
            var tensor = results.Single(r => r.Name == name).AsTensor<float>();
            Assert.Equal(shape, tensor.Dimensions.ToArray());
            var actual = tensor.ToArray();
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < actual.Length; ++i)
                Assert.InRange(Math.Abs(expected[i] - actual[i]), 0, 1e-5);
        }

        static float[] Values(int size, int factor) =>
            Enumerable.Range(0, size).Select(i => ((i * factor + 2) % 17 - 8) * .125f).ToArray();
    }
}
