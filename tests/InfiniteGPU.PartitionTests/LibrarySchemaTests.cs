using InfiniteGPU.Compute.Operators;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class LibrarySchemaTests
{
    [Fact]
    public void OnnxUsesTheLatestCompatibleSchemaWithOptionalAndVariadicSlots()
    {
        var schemas = LibrarySchemas.Standard;
        Assert.Equal("1.21.0", schemas.OnnxVersion);
        Assert.Equal(14, schemas.Onnx(new("", "Add", 17))?.Since);
        Assert.Equal(13, schemas.Onnx(new("", "Add", 13))?.Since);
        Assert.Null(schemas.Onnx(new("vendor", "Add", 17)));
        Assert.Null(schemas.Onnx(new("", "MatMulInteger", 9)));
        var loop = schemas.Onnx(new("", "Loop", 18))!;
        loop.CheckCall(["", "cond", "carry"], ["result"], ["body"]);
        Assert.Throws<InvalidDataException>(() => loop.CheckCall(["", "cond"], [], ["body"]));
        Assert.Throws<InvalidDataException>(() => loop.CheckCall(["", "cond"], ["result"], []));
        var matmul = schemas.Onnx(new("", "MatMul", 18))!;
        Assert.Throws<InvalidDataException>(() => matmul.CheckCall(["x", ""], ["y"], []));
        Assert.Throws<InvalidDataException>(() => matmul.CheckCall(["x", "y", "z"], ["out"], []));
        Assert.Throws<InvalidDataException>(() => matmul.CheckCall(["x", "y"], ["out"], ["a", "a"]));
    }

    [Fact]
    public void AtenUsesThePinnedVersionAndExactOverload()
    {
        var schemas = LibrarySchemas.Standard;
        Assert.Equal("2.10.0", schemas.TorchVersion);
        Assert.False(schemas.Aten("2.10.0", "aten.add.Tensor")!.WritesState);
        var inplace = schemas.Aten("2.10.0+cpu", "aten.add_.Tensor")!;
        Assert.True(inplace.WritesState);
        Assert.True(inplace.Inputs[0].Alias!.Write);
        Assert.Equal(2, schemas.Aten("2.10.0", "aten.mm.default")!.Inputs.Length);
        Assert.Null(schemas.Aten("2.10.1", "aten.mm.default"));
        Assert.Null(schemas.Aten("2.10.0", "aten.abs.fictional"));
        Assert.Null(schemas.Aten("2.10.0", "custom.mm.default"));
    }
}
