using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Operators;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class ProjectionPartitionTests
{
    private static readonly OperatorSchema MatMul = OperatorSchemas.Standard.Resolve(OperatorKey.Onnx("ai.onnx", "MatMul", 18));

    [Theory]
    [InlineData(2, 2, false, false, 0, 1, 1, 0, 2)]
    [InlineData(2, 2, true, true, 1, 0, 0, 1, 2)]
    [InlineData(3, 5, false, false, 1, 4, 2, 3, 5)]
    [InlineData(5, 3, false, false, 3, 2, 4, 1, 5)]
    [InlineData(1, 3, false, false, -1, 2, 0, 1, 2)]
    [InlineData(4, 1, false, false, 2, -1, 3, 0, 3)]
    [InlineData(1, 1, false, false, -1, -1, 0, 0, 0)]
    public void LogicalAxesRespectStorageAndBroadcasting(int input, int weight, bool transA, bool transB,
        int m, int n, int inputK, int weightK, int rank)
    {
        bool Resolve(ProjectionAxis axis, out ProjectionPartition value) =>
            ProjectionPartition.TryResolve(MatMul, input, weight, transA, transB, axis, out value);
        Assert.True(Resolve(ProjectionAxis.Contracted, out var common));
        Assert.Equal((inputK, weightK, -1, rank), (common.InputAxis, common.WeightAxis, common.OutputAxis, common.OutputRank));
        Assert.Equal((Exchange.Sum, Exchange.Concatenate, Exchange.Concatenate),
            (common.OutputExchange, common.InputGradient, common.WeightGradient));
        Assert.True(common.IncludesBias(0));
        Assert.False(common.IncludesBias(2));
        Assert.Equal(m != -1, Resolve(ProjectionAxis.Rows, out var rows));
        if (m != -1)
        {
            Assert.Equal((m, -1, rank - (weight == 1 ? 1 : 2)), (rows.InputAxis, rows.WeightAxis, rows.OutputAxis));
            Assert.Equal((Exchange.Concatenate, Exchange.Concatenate, Exchange.Sum),
                (rows.OutputExchange, rows.InputGradient, rows.WeightGradient));
            Assert.True(rows.IncludesBias(2));
        }
        Assert.Equal(n != -1, Resolve(ProjectionAxis.Columns, out var columns));
        if (n != -1)
        {
            Assert.Equal((-1, n, rank - 1), (columns.InputAxis, columns.WeightAxis, columns.OutputAxis));
            Assert.Equal((Exchange.Concatenate, Exchange.Sum, Exchange.Concatenate),
                (columns.OutputExchange, columns.InputGradient, columns.WeightGradient));
            Assert.True(columns.IncludesBias(2));
        }
    }

    [Fact]
    public void OnlyDeclaredPureProjectionsAllowSharding()
    {
        var registry = OperatorSchemas.Standard;
        Assert.False(Eligible(registry.Resolve(OperatorKey.Onnx("custom", "MatMul", 18))));
        Assert.False(Eligible(registry.Resolve(OperatorKey.Onnx("", "NewMatrixOp", 18))));
        Assert.False(Eligible(registry.Resolve(OperatorKey.Onnx("", "MatMulInteger", 9))));
        Assert.False(Eligible(registry.Resolve(OperatorKey.Onnx("", "Softmax", 18))));
        Assert.False(Eligible(MatMul with { Effects = OperatorEffects.State }));
        Assert.False(Eligible(MatMul with { Effects = OperatorEffects.Random }));
        Assert.False(ProjectionPartition.TryResolve(MatMul, 0, 2, false, false, ProjectionAxis.Contracted, out _));
        Assert.False(ProjectionPartition.TryResolve(MatMul, 2, 1, false, true, ProjectionAxis.Contracted, out _));
        Assert.True(Eligible(MatMul));

        static bool Eligible(OperatorSchema schema) =>
            ProjectionPartition.TryResolve(schema, 2, 2, false, false, ProjectionAxis.Contracted, out _);
    }

    [Fact]
    public void TiedInputsReceiveOneSummedGradientAndDisjointRowsRemainIndependent()
    {
        var columns = ProjectionPartition.Linear(ProjectionAxis.Columns);
        Assert.Equal(0, columns.WeightAxis);
        Assert.Equal(1, ProjectionPartition.Linear(ProjectionAxis.Contracted).WeightAxis);
        float[] input = [2, 3, -1];
        float[] weight = [1, 3, 0, 0, 0];
        TensorReduction.Merge(columns.InputGradient, input, [4, -1, 2]);
        TensorReduction.Merge(columns.WeightGradient, weight.AsSpan(2), [2, 1, -4]);
        Assert.Equal(new float[] { 6, 2, 1 }, input);
        Assert.Equal(new float[] { 1, 3, 2, 1, -4 }, weight);
        Assert.Throws<ArithmeticException>(() => TensorReduction.Merge(Exchange.Concatenate, input, [1, float.NaN, 2]));
        Assert.Throws<ArithmeticException>(() => TensorReduction.Merge(Exchange.Sum, input, [1, float.PositiveInfinity, 2]));
        Assert.Throws<InvalidDataException>(() => TensorReduction.Merge(Exchange.Sum, input, [1, 2]));
        Assert.Throws<InvalidDataException>(() => TensorReduction.Merge(Exchange.Gather, input, [1, 2, 3]));
    }
}
