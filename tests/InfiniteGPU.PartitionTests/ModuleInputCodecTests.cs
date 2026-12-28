using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class ModuleInputCodecTests
{
    private static ReviewedModuleInput Port(string dtype, params long[] shape) => new("x", dtype, [.. shape], 0);

    private static byte[] Encode(ReviewedModuleInput port, string payload, int maxBytes = 1024) =>
        ModuleInputCodec.EncodeJson(port, payload, maxBytes, default);

    [Theory]
    [InlineData("bool", "[true,false]", "0100")]
    [InlineData("int8", "[-128,127]", "807f")]
    [InlineData("uint8", "[0,255]", "00ff")]
    [InlineData("int16", "[-32768,32767]", "0080ff7f")]
    [InlineData("uint16", "[1,65535]", "0100ffff")]
    [InlineData("int32", "[-2147483648,2147483647]", "00000080ffffff7f")]
    [InlineData("uint32", "[1,4294967295]", "01000000ffffffff")]
    [InlineData("int64", "[-9223372036854775808,9223372036854775807]", "0000000000000080ffffffffffffff7f")]
    [InlineData("uint64", "[9007199254740993,18446744073709551615]", "0100000000002000ffffffffffffffff")]
    [InlineData("float16", "[1.5,-2.25]", "003e80c0")]
    [InlineData("float16", "[5.960464477539063e-8,65504]", "0100ff7b")]
    [InlineData("float32", "[0.1,-0e6]", "cdcccc3d00000080")]
    [InlineData("float64", "[1.0,2.5e-1]", "000000000000f03f000000000000d03f")]
    public void ReviewedTypeAndLittleEndianPayloadArePreserved(string type, string json, string hex)
    {
        var file = Encode(Port(type, 2), json);
        Assert.Equal(new long[] { 2 }, LocalArray.Read(file, type, output: true));
        Assert.Equal(Convert.FromHexString(hex), file[NumpyTensor.PayloadOffset(file)..]);
    }

    [Fact]
    public void PreservesScalarEmptyAxesAndContiguousRows()
    {
        var scalar = Encode(Port("float32"), " 3.25 ");
        Assert.Empty(LocalArray.Read(scalar, "float32"));
        Assert.Equal(3.25f, BitConverter.ToSingle(scalar, NumpyTensor.PayloadOffset(scalar)));
        var empty = Encode(Port("bool", 2, 0), "[[],[]]");
        Assert.Equal(new long[] { 2, 0 }, LocalArray.Read(empty, "bool"));
        Assert.Equal(NumpyTensor.PayloadOffset(empty), empty.Length);
        var matrix = Encode(Port("uint8", 2, 2), "[[1,2], [3,4]]");
        Assert.Equal(new long[] { 2, 2 }, LocalArray.Read(matrix, "uint8"));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, matrix[NumpyTensor.PayloadOffset(matrix)..]);
    }

    [Theory]
    [InlineData("bool", "1")]
    [InlineData("int8", "128")]
    [InlineData("uint8", "-1")]
    [InlineData("int16", "-32769")]
    [InlineData("uint16", "65536")]
    [InlineData("int32", "1.5")]
    [InlineData("int32", "1e2")]
    [InlineData("uint32", "4294967296")]
    [InlineData("int64", "9223372036854775808")]
    [InlineData("uint64", "18446744073709551616")]
    [InlineData("float16", "1e5")]
    [InlineData("float16", "-1e-8")]
    [InlineData("float32", "1e39")]
    [InlineData("float32", "-1e-48")]
    [InlineData("float64", "1e310")]
    [InlineData("float64", "1e-500")]
    [InlineData("float64", "NaN")]
    [InlineData("float32", "true")]
    [InlineData("float32", "\"1\"")]
    [InlineData("int32", "[1]")]
    [InlineData("bfloat16", "1")]
    [InlineData("float8_e4m3fn", "1")]
    [InlineData("float8_e5m2", "1")]
    public void RejectsLossyCastsAndUnsupportedScalarTypes(string type, string json) =>
        Assert.Throws<InvalidDataException>(() => Encode(Port(type), json));

    [Theory]
    [InlineData("[1,2,3,4]")]
    [InlineData("[[1],[2,3,4]]")]
    [InlineData("[[1,2,3],[4]]")]
    [InlineData("[[1,2],[3]]")]
    [InlineData("[[1,2],[3,4],[]]")]
    [InlineData("[[1,2],[3,null]]")]
    [InlineData("[[1,2],[3,4]] 1")]
    [InlineData("[[1,2],[3,4],]")]
    [InlineData("{\"dtype\":\"float32\",\"shape\":[2,2],\"data\":[1,2,3,4]}")]
    public void RejectsIncorrectShapeAndUnexpectedTokens(string json) =>
        Assert.Throws<InvalidDataException>(() => Encode(Port("float32", 2, 2), json));

    [Fact]
    public void LimitsCoverTheHeaderTextAndUntrustedDimensions()
    {
        var port = Port("int32", 2);
        int size = Encode(port, "[1,2]").Length;
        Assert.Equal(size, Encode(port, "[1,2]", size).Length);
        Assert.Throws<InvalidDataException>(() => Encode(port, "[1,2]", size - 1));
        Assert.Throws<InvalidDataException>(() => Encode(port, "[1,2]", 7));
        Assert.Throws<InvalidDataException>(() => Encode(port, "[1,2]" + new string(' ', 2 << 20)));
        Assert.Throws<InvalidDataException>(() => Encode(Port("bool", -1), "[true]"));
        Assert.Throws<InvalidDataException>(() => Encode(Port("bool", 1L << 32), "[true]"));
        Assert.Throws<InvalidDataException>(() => Encode(Port("float64", 1 << 29), "[1]", int.MaxValue));
        Assert.Throws<InvalidDataException>(() => Encode(Port("float64", 100000, 100000), "[[1]]"));
        Assert.Throws<InvalidDataException>(() => Encode(Port("bool", new long[17]), "[]"));
        Assert.Throws<OperationCanceledException>(() => ModuleInputCodec.EncodeJson(port, "[1,2]", size, new(true)));
    }
}
