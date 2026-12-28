using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class DenseViewAdapterTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReinterpretsDenseWordsThroughTypedCpuPorts(bool toInteger)
    {
        ScalarType from = toInteger ? ScalarType.Float32 : ScalarType.Int32;
        ScalarType to = toInteger ? ScalarType.Int32 : ScalarType.Float32;
        var spec = new TensorSpec(from, [2, 3]);
        var signature = AtenOperations.Resolve("view_copy", "dtype")!;
        var view = AtenOperations.BindCall(signature, [spec], new(new AtenType("dtype", to)));
        Assert.IsType<TensorBitCast>(view.Operation);
        var region = new Region([spec], [new(view.Operation, [0])], [1], 1024);
        var payload = RegionModel.CompileCpu(region, default);
        var model = ModelProto.Parser.ParseFrom(payload);
        var decoded = RegionModel.ReadCpu(model, payload, region.TensorBytes, default);
        int[] bits = [0, int.MinValue, 0x7FC00001, 0x7F800000, 1, -1];
        byte[] source = MemoryMarshal.AsBytes(bits.AsSpan()).ToArray();
        RegionPackage.Validate(decoded, [source], default);
        var result = RegionRuntime.ManagedOnly.Execute(decoded, [source], default, default);
        Assert.Equal(to, decoded.Values[1].Type);
        Assert.Equal(source, Assert.Single(result.Tensors));
        model.Graph.Node[0].Attribute.Single().Ints[0] = (int)ScalarType.Bool;
        Assert.Throws<InvalidDataException>(() =>
            RegionModel.ReadCpu(model, model.ToByteArray(), region.TensorBytes, default));
    }

    [Fact]
    public void AliasesStayInternalAndAViewCannotAlterWordWidth()
    {
        var spec = new TensorSpec(ScalarType.Float32, [2, 3]);
        var view = AtenOperations.Resolve("view", "dtype")!;
        var args = new AtenArguments(new AtenType("dtype", ScalarType.Int32));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(view, [spec], args));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(view, [new(ScalarType.Int64, [2])], args,
            internalView: true));
        foreach (var overload in new[] { "", "a" })
        {
            var schema = AtenOperations.Resolve("numpy_T", overload)!;
            Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, [spec], new()));
            var result = AtenOperations.BindCall(schema, [spec], new(), internalView: true);
            Assert.Equal(new long[] { 3, 2 }, result.Result.Dimensions);
        }
    }

    [Fact]
    public void StridedUpdateRequiresOneNonOverlappingAxisAndNoStorageOffset()
    {
        var signature = AtenOperations.Resolve("as_strided_scatter", "")!;
        var input = new TensorSpec(ScalarType.Float32, [2, 3]);
        var updates = new TensorSpec(ScalarType.Float32, [2, 2]);
        AtenBinding Bind(long a, long b, long? offset = null)
        {
            var size = new AtenIntegers("size", [2, 2]);
            var stride = new AtenIntegers("stride", [a, b]);
            return AtenOperations.BindCall(signature, [input, updates], offset is not long value
                ? new(size, stride) : new(size, stride, new AtenInteger("storage_offset", value)));
        }
        Assert.IsType<SliceUpdate>(Bind(3, 2).Operation);
        Assert.Throws<NotSupportedException>(() => Bind(3, 0));
        Assert.Throws<NotSupportedException>(() => Bind(3, 2, 0));
        Assert.Throws<NotSupportedException>(() => Bind(1, 2));
        Assert.Throws<InvalidDataException>(() => Bind(3, 3));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(0)]
    [InlineData(3)]
    public void FlatDiagonalUsesEveryLogicalElementOnce(int offset)
    {
        var spec = new TensorSpec(ScalarType.Float32, [2, 2]);
        var call = AtenOperations.BindCall(AtenOperations.Resolve("diagflat", "")!, [spec],
            new(new AtenInteger("offset", offset)));
        int width = 4 + Math.Abs(offset);
        Assert.Equal(new long[] { width, width }, call.Result.Dimensions);
        var region = new Region([spec], [new(call.Operation, [0])], [1], 4096);
        Assert.Throws<InvalidDataException>(() => new Region([spec], region.Steps, [1], region.TensorBytes - 1));
        var input = MemoryMarshal.AsBytes(new float[] { 1, 2, 3, 4 }.AsSpan()).ToArray();
        var output = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, [input], default, default);
        var expected = new float[width * width];
        for (int i = 0; i < 4; i++) expected[(i - Math.Min(offset, 0)) * width + i + Math.Max(offset, 0)] = i + 1;
        Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(Assert.Single(output.Tensors)).ToArray());
    }
}
