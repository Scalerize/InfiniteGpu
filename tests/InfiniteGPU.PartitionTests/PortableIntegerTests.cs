using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PortableIntegerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnsignedOrderPreservesTiesAndBothSidesOfTheSignBit(bool largest)
    {
        const ulong mid = 1UL << 63;
        ulong[] data =
        [
            1, mid, 0, mid - 1, ulong.MaxValue, mid + 1,
            mid + 7, mid - 8, mid + 7, mid - 7, mid + 8, mid - 8,
            1, 1, ulong.MaxValue, 0, 0, ulong.MaxValue
        ];
        var model = Model();
        model.OpsetImport[0].Version = 18;
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 13, "batch", 6));
        graph.Initializer.Add(new TensorProto { Name = "k", DataType = 7, Dims = { 1 }, Int64Data = { 4 } });
        var op = Op("TopK", ["data", "k"], "values", "index");
        op.Attribute.Add(new AttributeProto { Name = "largest", Type = AttributeProto.Types.AttributeType.Int, I = largest ? 1 : 0 });
        graph.Node.Add(op);
        graph.Output.Add(Tensor("values", 13, "batch", 4));
        graph.Output.Add(Tensor("index", 7, "batch", 4));
        var result = Run(model, [Input("data", data, 3, 6)]);
        var expected = data.Chunk(6).SelectMany(row => row.Select((value, i) => (value, i))
            .OrderBy(x => largest ? ~x.value : x.value).ThenBy(x => x.i).Take(4)).ToArray();
        Assert.Equal(expected.Select(x => x.value), result["values"].AsTensor<ulong>().ToArray());
        Assert.Equal(expected.Select(x => (long)x.i), result["index"].AsTensor<long>().ToArray());
    }

    [Fact]
    public void AFullWidthUnsignedSelectionRoundTripsExactly()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("mask", 9, "batch", 1));
        graph.Input.Add(Tensor("x", 13, "batch", 2));
        graph.Input.Add(Tensor("y", 13, "batch", 2));
        graph.Node.Add(Op("Where", ["mask", "x", "y"], "values"));
        graph.Output.Add(Tensor("values", 13, "batch", 2));
        const ulong top = ulong.MaxValue;
        var result = Run(model,
        [
            Input("mask", new bool[] { true, false, false }, 3, 1),
            Input("x", new ulong[] { top, top - 1, 0, 0, 0, 0 }, 3, 2),
            Input("y", new ulong[] { 0, 1, 2, 1UL << 63, 4, top }, 3, 2)
        ]);
        Assert.Equal(new ulong[] { top, top - 1, 2, 1UL << 63, 4, top }, result["values"].AsTensor<ulong>().ToArray());
    }

    [Fact]
    public void OnlyTheExponentIsWidenedAndLargeOddPowersStayOdd()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("base", 1, "batch", 1));
        graph.Input.Add(Tensor("exponent", 12, "batch", 2));
        graph.Node.Add(Op("Pow", ["base", "exponent"], "values"));
        graph.Output.Add(Tensor("values", 1, "batch", 2));
        var result = Run(model,
        [
            Input("base", new float[] { -1, 3, .5f }, 3, 1),
            Input("exponent", new uint[] { uint.MaxValue, uint.MaxValue - 1, 3, 1, 0, 2 }, 3, 2)
        ]);
        Assert.Equal(new float[] { -1, 1, 27, 3, 1, .25f }, result["values"].AsTensor<float>().ToArray());

        var rule = new KernelPrecision(RuntimeKernels.Desktop);
        var schema = LibrarySchemas.Standard.Onnx(new("", "Pow", 17))!;
        Assert.Equal(ScalarType.UInt64, rule.ComputeType(schema, "T1", ScalarType.UInt64));
        Assert.Equal(ScalarType.UInt32, rule.ComputeType(schema, "T", ScalarType.UInt32));
    }

    [Fact]
    public void UInt64PowerSeparatesTheLowBitFromTheFloatingMagnitude()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("base", 1, "batch", 1));
        graph.Input.Add(Tensor("exponent", 13, "batch", 2));
        graph.Node.Add(Op("Pow", ["base", "exponent"], "values"));
        graph.Output.Add(Tensor("values", 1, "batch", 2));
        var result = Run(model,
        [
            Input("base", new float[] { -1, 3, .5f, -1, -1 }, 5, 1),
            Input("exponent", new ulong[] { ulong.MaxValue, ulong.MaxValue - 1, 3, 1, 0, 2,
                1UL << 63, (1UL << 63) + 1, (1UL << 53) + 1, 1UL << 53 }, 5, 2)
        ]);
        Assert.Equal(new float[] { -1, 1, 27, 3, 1, .25f, 1, -1, -1, 1 }, result["values"].AsTensor<float>().ToArray());
    }

    [Fact]
    public void NegativeZeroDependsOnTheFullUnsignedExponent()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 11, 1));
        graph.Input.Add(Tensor("powers", 13, 4));
        graph.Node.Add(Op("Pow", ["x", "powers"], "y"));
        graph.Output.Add(Tensor("y", 11, 4));
        var inputs = new[] { Input("x", new[] { -0d }, 1),
            Input("powers", new ulong[] { 0, 1, ulong.MaxValue - 1, ulong.MaxValue }, 4) };
        var program = PortableKernels.Lower(model, default).ToByteArray();
        var y = Inference.Run(program, inputs)["y"].AsTensor<double>();
        Assert.Equal(new[] { 1d, -0d, 0d, -0d }.Select(BitConverter.DoubleToInt64Bits),
            y.Select(BitConverter.DoubleToInt64Bits));
    }

    private static Dictionary<string, NamedOnnxValue> Run(ModelProto model, NamedOnnxValue[] data)
    {
        byte[] source = model.ToByteArray();
        using var stream = new MemoryStream(source);
        var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
        Assert.Equal(GraphRequirements.Inspect(model), profile);
        Assert.True((profile!.Operators & KernelProfileDto.SpecializedShapes) != 0);
        var lowered = PortableKernels.Lower(model, default);
        Assert.NotSame(model, lowered);
        Assert.Equal(source, model.ToByteArray());
        Assert.Same(lowered, PortableKernels.Lower(lowered, default));
        var admission = new ExecutionAdmission(source, 1 << 20, 1 << 20, default);
        admission.Verify(data, default);
        var full = Inference.Run(admission.Executable, data);
        admission.VerifyOutputs(full.Values.Select(v => InferenceTensors.Copy(v, 1 << 20)).ToArray());
        var stages = Compiler.Compile(source, data, 1 << 20, 2, microBatchCount: 2);
        Assert.Equal(2, stages.Count);
        for (int i = 0; i < 2; i++)
            Inference.Compare(admission.Executable, stages, InferenceTensors.Slice(data, i, 2).ToArray());
        return full;
    }
}
