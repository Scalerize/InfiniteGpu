using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ScatterWindowTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Data = new(ScalarType.Float32, [2, 3]);
    private static readonly TensorSpec Vector = new(ScalarType.Int64, [2]);
    private static readonly TensorSpec Scalar = new(ScalarType.Float32, []);
    private static readonly IndexedOperation Fill = new(OperationKind.ScatterElements, axis: -1,
        axisVector: true, scalarUpdate: true);

    [Fact]
    public void BudgetCoversVectorAndScalarBroadcastWithoutEmbeddingData()
    {
        // Data and output, index vector and scalar, uniqueness bitmap, two
        // shape vectors, reshaped index, expanded indices and updates.
        const long required = 48 + 16 + 4 + 1 + 32 + 16 + 32 + 16;
        var region = Program(Fill, required);
        Assert.Equal(required, region.TensorBytes);
        Assert.Equal(18L, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Program(Fill, required - 1));
        var compiled = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, compiled);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(compiled, default));
        var model = ModelProto.Parser.ParseFrom(compiled);
        Assert.Equal(new[] { "Reshape", "Expand", "Expand", "ScatterElements" },
            model.Graph.Node.Select(node => node.OpType));
        Assert.Equal(2, model.Graph.Initializer.Count);
        Assert.All(model.Graph.Initializer, shape =>
        {
            Assert.Equal((int)ScalarType.Int64, shape.DataType);
            Assert.Equal(2, shape.Int64Data.Count);
        });
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        byte[][] data = [Bytes<float>([1, 2, 3, 4, 5, 6]), Bytes<long>([-1, 0]), Bytes<float>([-4])];
        var result = cpu.Execute(region, data, default, default).Tensors.Single();
        Assert.Equal(new float[] { -4, 2, -4, -4, 5, -4 }, MemoryMarshal.Cast<byte, float>(result).ToArray());
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } adapter)
        {
            var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
            ICompiledRegion session;
            try { session = gpu.Compile(region, default); }
            catch (RegionUnavailableException)
            {
                log.WriteLine("The strict DirectML provider declined this scatter before execution.");
                return;
            }
            using (session)
            {
                Assert.Equal(result, Assert.Single(session.Run(data, default)));
                log.WriteLine("Verified all six scatter values on strict DirectML.");
            }
        }
    }

    [Fact]
    public void ShapeAndIndexFailuresPrecedeProviderExecution()
    {
        var region = Program(Fill, 4096);
        var nonnegative = Program(new(OperationKind.ScatterElements, axis: 1, axisVector: true,
            scalarUpdate: true, allowNegative: false), 4096);
        Assert.Throws<InvalidDataException>(() => nonnegative.ValidateIndexedInputs([[], Bytes<long>([0, -1]), []], default));
        Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([[], Bytes<long>([2, -1]), []], default));
        Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([[], Bytes<long>([0, 3]), []], default));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(Fill, [Data, Vector, Data]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(Fill, [Data, new(ScalarType.Int64, [2, 1]), Scalar]));
        Assert.Throws<InvalidDataException>(() => new IndexedOperation(OperationKind.ScatterND, axisVector: true));
        Assert.Throws<InvalidDataException>(() => new IndexedOperation(OperationKind.GatherND, scalarUpdate: true));
    }

    private static Region Program(IndexedOperation operation, long budget) =>
        new([Data, Vector, Scalar], [new(operation, [0, 1, 2])], [3], budget);

    private static byte[] Bytes<T>(ReadOnlySpan<T> data) where T : unmanaged => MemoryMarshal.AsBytes(data).ToArray();
}
