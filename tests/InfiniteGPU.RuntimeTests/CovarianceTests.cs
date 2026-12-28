using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class CovarianceTests
{
    [Theory]
    [InlineData(OperationKind.Covariance, 0)]
    [InlineData(OperationKind.Covariance, 1)]
    [InlineData(OperationKind.Correlation, 1)]
    public void MatrixRowsProduceSampleMoments(OperationKind kind, int correction)
    {
        float[] x = [1, 2, 4, -1, 5, 1, 3, 5, -2, 1, 6, 0];
        var op = new CovarianceMatrix(kind, correction);
        TensorSpec[] inputs = [new(ScalarType.Float32, [3, 4])];
        var program = new Region(inputs, [new(op, [0])], [1], 4096);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [new(op, [0])], [1], program.TensorBytes - 1));
        using var session = OrtRegionBackend.Cpu(1).Compile(program, default);
        var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(
            session.Run([MemoryMarshal.AsBytes(x.AsSpan()).ToArray()], default)));
        Assert.Equal(9, actual.Length);

        double Moment(int row, int column)
        {
            double sum = 0, left = 0, right = 0;
            for (int k = 0; k < 4; ++k)
            {
                double a = x[4 * row + k], b = x[4 * column + k];
                sum += a * b;
                left += a;
                right += b;
            }
            return (sum - left * right / 4) / (4 - correction);
        }

        for (int i = 0; i < 3; ++i)
            for (int j = 0; j < 3; ++j)
            {
                var value = Moment(i, j);
                if (kind == OperationKind.Correlation) value /= Math.Sqrt(Moment(i, i) * Moment(j, j));
                Assert.Equal((float)value, actual[3 * i + j], .000002f);
            }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UndefinedOneVariableCorrelationReturnsScalarNaN(bool vector)
    {
        var op = new CovarianceMatrix(OperationKind.Correlation);
        var program = new Region([new(ScalarType.Float32, vector ? [3] : [1, 3])], [new(op, [0])], [1], 4096);
        Assert.Empty(program.Values[1].Dimensions);
        using var session = OrtRegionBackend.Cpu(1).Compile(program, default);
        var output = Assert.Single(session.Run([new byte[3 * sizeof(float)]], default));
        Assert.True(float.IsNaN(BitConverter.ToSingle(output)));
    }

    [Fact]
    public void RejectsUnsupportedAxesWeightsTypesAndDegrees()
    {
        var op = new CovarianceMatrix(OperationKind.Covariance);
        Assert.Throws<InvalidDataException>(() => op.Extent([3, 2, 1]));
        Assert.Throws<InvalidDataException>(() => op.Extent([4097, 2]));
        Assert.Throws<InvalidDataException>(() => op.Extent([3, 1]));
        Assert.Throws<InvalidDataException>(() => new CovarianceMatrix(OperationKind.Correlation, 0));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [new(ScalarType.Int64, [3, 2])]));
        var sample = new TensorSpec(ScalarType.Float32, [2, 3]);
        var weights = new TensorSpec(ScalarType.Float32, [3]);
        var schema = AtenOperations.Resolve("cov", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, [sample, weights], new()));
    }
}
