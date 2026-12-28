using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedAffineTests
{
    [Fact]
    public void MetadataDistinguishesConjugatedViewsAndPerTensorAffineDescriptors()
    {
        var complex = new TensorMetadata(new(ScalarType.Complex64, [2]), [1], 0, true, null);
        Assert.True(complex.Read(TensorProperty.IsComplex).Scalar.Boolean);
        Assert.True(complex.Read(TensorProperty.IsSigned).Scalar.Boolean);
        Assert.True(complex.Read(TensorProperty.IsConjugated).Scalar.Boolean);
        Assert.Throws<NotSupportedException>(() => complex.Read(TensorProperty.QuantizationScale));
        var quantized = new TensorSpec(ScalarType.UInt8, [2], true);
        var meta = new TensorMetadata(quantized, [1], 0, false, new(.0123456789, 17, false));
        Assert.Equal(2L, meta.ElementCount);
        Assert.Equal(.0123456789, meta.Read(TensorProperty.QuantizationScale).Scalar.Real);
        Assert.Equal(17L, meta.Read(TensorProperty.QuantizationZeroPoint).Scalar.Integer);
        Assert.Throws<NotSupportedException>(() => meta.Read(TensorProperty.IsSigned));
        Assert.Throws<InvalidDataException>(() => new TensorMetadata(quantized, [1], 0));
        Assert.Throws<InvalidDataException>(() => new TensorMetadata(quantized, [1], 0, false, new(.25, 4, true)));
        Assert.Throws<InvalidDataException>(() => new TensorMetadata(new(ScalarType.Float32, [2]), [1], 0, true, null));
    }

    [Fact]
    public void MetadataIsBoundedCountedAndCannotBeMistakenForStorage()
    {
        var encoded = new TensorSpec(ScalarType.Int8, [2, 3], affineQuantized: true);
        var raw = new TensorSpec(ScalarType.Int8, [2, 3]);
        Assert.Equal(AffineParameters.PrefixBytes + 6, encoded.Bytes);
        Assert.True(encoded.PhysicalPort().Matches(new(ScalarType.UInt8, [22])));
        Assert.Equal(RegionPackage.Header(encoded.PhysicalPort()), RegionPackage.Header(encoded));
        Assert.False(encoded.Matches(raw));
        Assert.Throws<InvalidDataException>(() => new TensorSpec(ScalarType.Float32, [2], true));
        Assert.Throws<InvalidDataException>(() => new TensorSpec(ScalarType.Int8, [int.MaxValue], true));
        Assert.Throws<InvalidDataException>(() => new TensorSpec(ScalarType.Int8, [1, 1, 1, 1, 1, 1, 1, 1, 1], true));
        Assert.Throws<InvalidDataException>(() => FxTensor.ByteCount(FxElementType.QInt8, [FxTensor.MaximumBytes]));
        Assert.Throws<InvalidDataException>(() => new FxTensor(FxElementType.QInt8, [2, 3], new byte[22]).Validate());
        Assert.Throws<InvalidDataException>(() => new FxTensor(FxElementType.QInt8, [2, 3], new byte[6]).Validate());
        Assert.Throws<InvalidDataException>(() => new AffineParameters(1, -1, false));
        Assert.Throws<InvalidDataException>(() => new AffineParameters(1, 128, true));
        Assert.Throws<InvalidDataException>(() => new AffineParameters(double.NaN, 0, true));
        var unpack = new QuantizedTensorOperation(AffineFunction.Dequantize, true);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(unpack, [raw]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(unpack, [new(ScalarType.UInt8, [2, 3], true)]));
        Assert.Throws<InvalidDataException>(() => new Region([encoded], [new(new MatrixResultCopy(), [0])], [1], 1024));
        Assert.Throws<NotSupportedException>(() =>
            RegionShapes.Infer(new MatrixRoutine(MatrixFunction.IntegerProduct), [encoded, new(ScalarType.Int8, [3, 1])]));
        var allocate = new QuantizedTensorOperation(AffineFunction.FromStorage, true, .5, 0);
        _ = new Region([raw], [new(allocate, [0])], [1], raw.Bytes + encoded.Bytes);
        Assert.Throws<InvalidDataException>(() => new Region([raw], [new(allocate, [0])], [1], raw.Bytes + encoded.Bytes - 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SignedAndUnsignedDynamicRangesRoundTripAcrossVectorBoundaries(bool signed)
    {
        int n = 2 * Vector<byte>.Count + 3;
        var values = Enumerable.Range(0, n).Select(i => (float)(i - (signed ? 2 : 0))).ToArray();
        values[0] = signed ? -128 : 0;
        values[^1] = signed ? 127 : 255;
        var data = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        var encode = new QuantizedTensorOperation(AffineFunction.Dynamic, signed);
        var decode = new QuantizedTensorOperation(AffineFunction.Dequantize, signed);
        var region = new Region([new(ScalarType.Float32, [n])],
            [new(encode, [0]), new(decode, [1])], [1, 2], 1 << 20);
        var result = RegionRuntime.ManagedOnly.Execute(region, [data], default, default);
        var meta = AffineParameters.Read(result.Tensors[0], signed);
        Assert.Equal(1d, meta.Scale);
        Assert.Equal(0, meta.ZeroPoint);
        Assert.Equal(data, result.Tensors[1]);
        var invalid = (byte[])data.Clone();
        BitConverter.GetBytes(float.NaN).CopyTo(invalid, 0);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(encode, [region.Values[0]],
            [invalid], region.Values[1], new byte[region.Values[1].Bytes], default));
    }

    [Fact]
    public void OnlyTheQuantizedDtypeIsAcceptedAndEngineDependentRangeIsRejected()
    {
        var x = new TensorSpec(ScalarType.Float32, [2, 3]);
        var schema = AtenOperations.Resolve("quantize_per_tensor_dynamic", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [x],
            new(new AtenType("dtype", ScalarType.Float32), new AtenFlag("reduce_range", false))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [x],
            new(new AtenType("dtype", ScalarType.Int8), new AtenFlag("reduce_range", true))));
    }

    [Fact]
    public void QuantizedPoolUsesTheOriginalStorageScaleAndBoundedCoordinates()
    {
        var parameters = new AffineParameters(.25, -2, true);
        var encoded = new TensorSpec(ScalarType.Int8, [1, 1, 2, 4], affineQuantized: true);
        var bytes = new byte[encoded.Bytes];
        parameters.Write(bytes);
        new byte[] { 254, 253, 240, 239, 251, 250, 245, 249 }.CopyTo(bytes, AffineParameters.PrefixBytes);
        var windows = new Pooling(OperationKind.MaxPool, [2, 2], [2, 2], [], []);
        var pool = new QuantizedTensorOperation(AffineFunction.MaxPool, true, windows: windows);
        var program = new Region([encoded], [new(pool, [0])], [1], 1024);
        RegionPackage.Validate(program, [bytes], default);
        Assert.Throws<InvalidDataException>(() => RegionPackage.Validate(program, [new byte[bytes.Length]], default));
        var wire = RegionModel.CompileCpu(program, default);
        var model = ModelProto.Parser.ParseFrom(wire);
        var restored = RegionModel.ReadCpu(model, wire, 1024, default);
        Assert.True(restored.Values[0].Matches(encoded));
        Assert.Equal(8L, RegionWork.Estimate(restored));
        var output = RegionRuntime.ManagedOnly.Execute(restored, [bytes], default, default).Tensors[0];
        Assert.Equal(parameters, AffineParameters.Read(output, true));
        Assert.Equal(new byte[] { 254, 249 }, output[AffineParameters.PrefixBytes..]);
        model.Graph.Input[0].Type.Denotation = "";
        Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(model, wire, 1024, default));
    }
}
