using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using static InfiniteGPU.Compute.Operators.RaggedAction;

namespace InfiniteGPU.RuntimeTests;

public sealed class RaggedBatchTests
{
    [Theory]
    [InlineData("_nested_tensor_storage_offsets")]
    [InlineData("_nested_tensor_strides")]
    [InlineData("_nested_tensor_size")]
    public void MetadataCannotSubstituteASmallerButInRangeDimension(string projection)
    {
        FxTensor[] tensors = [new(FxElementType.Float32, [2, 3, 2], new byte[48]),
            new(FxElementType.Int64, [2, 2], Longs(2, 2, 3, 2))];
        var binding = FxBinding.ForExecution(new(0, 2, [
            new(FxOp.Aten, 0, Call: new("_nested_from_padded", "", [0, 1], new())),
            new(FxOp.Aten, 2, Call: new(projection, "", [2], new()))
        ], [3]), tensors, 4096, false, default);
        FxTensor valid = projection switch
        {
            "_nested_tensor_storage_offsets" => new(FxElementType.Int64, [2], Longs(0, 4)),
            "_nested_tensor_strides" => new(FxElementType.Int64, [2, 2], Longs(2, 1, 2, 1)),
            _ => tensors[1]
        };
        binding.ValidateOutputs([valid]);
        var altered = (byte[])valid.Data.Clone();
        altered[^sizeof(long)]--;
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([valid with { Data = altered }]));
    }

    [Fact]
    public void JaggedAnchorIsBoundToOneOffsetVectorAndRejectsHoles()
    {
        var anchor = new RaggedBatch(JaggedAnchor, 2, 0, 1);
        var view = new RaggedBatch(JaggedLengthsView, 2, 2, 6);
        var projection = new RaggedBatch(JaggedValues, 2, 2, 6);
        RegionStep[] stages = [new(anchor, [1]), new(view, [0, 1, 3, 2]), new(projection, [4])];
        TensorSpec[] inputs = [new(ScalarType.Float32, [3, 2]), new(ScalarType.Int64, [3]), new(ScalarType.Int64, [2])];
        var region = new Region(inputs, stages, [5], 4096);
        var wire = RegionModel.CompileCpu(region, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 4096, default);
        byte[][] data = [Floats(1, 2, 3, 4, 5, 6), Longs(0, 1, 3), Longs(1, 2)];
        Assert.Equal(data[0], RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0]);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, stages, [3, 5], 4096));
        Assert.Throws<InvalidDataException>(() => new Region(inputs, stages, [4, 5], 4096));
        Assert.Throws<InvalidDataException>(() => new Region([.. inputs, inputs[1]],
            [new(anchor, [1]), new(view, [0, 3, 4, 2]), new(projection, [5])], [6], 4096));
        var check = new byte[region.Values[3].Bytes];
        var packed = new byte[region.Values[4].Bytes];
        void Check(byte[] offsets) => ManagedLinearAlgebra.Run(anchor, [inputs[1]],
            [offsets], region.Values[3], check, default);
        Assert.Throws<InvalidDataException>(() => Check(Longs(1, 2, 3)));
        Assert.Throws<InvalidDataException>(() => Check(Longs(0, 4, 3)));
        Assert.Throws<InvalidDataException>(() => Check(Longs(0, 1, long.MaxValue)));
        Check(data[1]);
        void Assemble(byte[] offsets, byte[] lengths) => ManagedLinearAlgebra.Run(view,
            [inputs[0], inputs[1], region.Values[3], inputs[2]], [data[0], offsets, check, lengths],
            region.Values[4], packed, default);
        Assert.Throws<InvalidDataException>(() => Assemble(Longs(0, 2, 3), data[2]));
        Assert.Throws<InvalidDataException>(() => Assemble(data[1], Longs(1, 1)));
        Assert.False(new RaggedBatch(JaggedLengths, 2, 2, 6).Consumes(new RaggedBatch(JaggedView, 2, 2, 6)));
        Assert.False(new RaggedBatch(Offsets, 2, 2, 6).Consumes(view));
        Assert.False(projection.Consumes(new RaggedBatch(Padded, 2, 2, 6)));
    }

    [Fact]
    public void MaskedRowsAreExcludedAndPaddingIsNeverInterpretedAsAScore()
    {
        var pack = new RaggedBatch(Masked, 2, 2, 12);
        var project = new RaggedBatch(RaggedAction.Attention, 2, 2, 12);
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 3, 2]), new(ScalarType.Bool, [2, 3]),
            new(ScalarType.Float32, [2, 1, 3, 3])];
        var program = new Region(inputs, [new(pack, [0, 1]), new(project, [2, 3])], [4], 4096);
        Assert.Equal(60, program.Values[3].Bytes);
        var model = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(model), model, 4096, default);
        Assert.Equal(pack, restored.Steps[0].Operation);
        Assert.Equal(project, restored.Steps[1].Operation);
        byte[][] data = [new byte[48], [1, 0, 0, 1, 1, 0],
            Floats(2000, 3000, 4000, 5, 6, 7, 8, 9, 10, -3000, -3000, 6, 1, 1, 7, 1, 2, 3)];
        var actual = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
        Assert.Equal(Floats(1, 0, 0, 0, 0, 0, 0, 0, 0, .5f, .5f, 0, .5f, .5f, 0, 0, 0, 0), actual);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(pack, [inputs[0], inputs[1]],
            [data[0], new byte[] { 1, 0, 1, 1, 0, 0 }], program.Values[3], new byte[60], default));
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(pack, [inputs[0], inputs[1]],
            [data[0], new byte[] { 1, 2, 0, 1, 0, 0 }], program.Values[3], new byte[60], default));
    }

    [Fact]
    public void BufferViewsRejectGapsAliasingNegativeLengthsAndWrongFeatureSize()
    {
        var op = new RaggedBatch(RaggedAction.Buffer, 2, 0, 6);
        TensorSpec[] inputs = [new(ScalarType.Float32, [6]), new(ScalarType.Int64, [2, 2]),
            new(ScalarType.Int64, [2, 2]), new(ScalarType.Int64, [2])];
        var packed = RegionShapes.Infer(op, inputs);
        var data = new byte[packed.Bytes];
        void Pack(byte[] sizes, byte[] strides, byte[] offsets) => ManagedLinearAlgebra.Run(op, inputs,
            [Floats(1, 2, 3, 4, 5, 6), sizes, strides, offsets], packed, data, default);
        var expected = Longs(1, 2, 2, 2);
        var step = Longs(2, 1, 2, 1);
        var starts = Longs(0, 2);
        Assert.Throws<InvalidDataException>(() => Pack(expected, step, Longs(0, 1)));
        Assert.Throws<InvalidDataException>(() => Pack(expected, step, Longs(0, 3)));
        Assert.Throws<InvalidDataException>(() => Pack(expected, Longs(2, 1, 1, 1), starts));
        Assert.Throws<InvalidDataException>(() => Pack(Longs(-1, 2, 2, 2), step, starts));
        Assert.Throws<InvalidDataException>(() => Pack(Longs(1, 2, 2, 3), step, starts));
        Assert.Throws<InvalidDataException>(() => Pack(Longs(1, 2, 1, 2), step, starts));
        Pack(expected, step, starts);
        var output = new RaggedBatch(ToPadded, 2, 2, 6, 3, -1.5f);
        TensorSpec spec = new(ScalarType.Float32, [2, 3, 2]);
        var value = new byte[spec.Bytes];
        ManagedLinearAlgebra.Run(output, [packed], [data], spec, value, default);
        Assert.Equal(Floats(1, 2, -1.5f, -1.5f, -1.5f, -1.5f, 3, 4, 5, 6, -1.5f, -1.5f), value);
        data.AsSpan()[4..8].Fill(255);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(output, [packed], [data], spec, value, default));
    }

    [Fact]
    public void BatchCannotCrossAPortAndTheDeclaredWorstCaseIsCharged()
    {
        var op = new RaggedBatch(Padded, 2, 2, 12);
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 3, 2]), new(ScalarType.Int64, [2, 2])];
        RegionStep pack = new(op, [0, 1]);
        var sink = new RaggedBatch(Offsets, 2, 2, 12);
        RegionStep project = new(sink, [2]);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [pack, project], [2, 3], 500));
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [pack], [2], 500));
        Assert.Throws<InvalidDataException>(() => new Region([new(ScalarType.UInt8, [60])], [new(sink, [0])], [1], 500));
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [pack, project], [3], 155));
        Assert.Throws<InvalidDataException>(() => new RaggedBatch(Padded, 1, 1, int.MaxValue));
        var program = new Region(inputs, [pack, project], [3], 156);
        Assert.True(program.IsPairedResult(1));
        byte[][] data = [new byte[48], Longs(2, 2, 3, 2)];
        Assert.Equal(Longs(0, 4), RegionRuntime.ManagedOnly.Execute(program, data, default, default).Tensors[0]);
    }

    [Fact]
    public void SumGradientRequiresMatchingLengthsAndAUnitLastAxis()
    {
        var source = new RaggedBatch(Padded, 2, 2, 12);
        var scalar = new RaggedBatch(Padded, 2, 1, 6);
        var op = new RaggedBatch(SumGradient, 2, 2, 12);
        Assert.False(op.AcceptsGradient(source));
        Assert.True(op.AcceptsGradient(scalar));
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 3, 1]), new(ScalarType.Int64, [2, 2]),
            new(ScalarType.Float32, [2, 3, 2]), new(ScalarType.Int64, [2, 2])];
        RegionStep[] stages = [new(scalar, [0, 1]), new(source, [2, 3]), new(op, [4, 5]),
            new(new RaggedBatch(ToPadded, 2, 2, 12, 3, -2), [6])];
        var program = new Region(inputs, stages, [7], 4096);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, stages, [4, 7], 4096));
        byte[][] data = [Floats(4, 7, 9, 6, 8, 2), Longs(1, 1, 2, 1), new byte[48], Longs(1, 2, 2, 2)];
        Assert.Equal(Floats(4, 4, -2, -2, -2, -2, 6, 6, 8, 8, -2, -2),
            RegionRuntime.ManagedOnly.Execute(program, data, default, default).Tensors[0]);
        var upstream = new byte[program.Values[4].Bytes];
        var batch = new byte[program.Values[5].Bytes];
        ManagedLinearAlgebra.Run(scalar, inputs[..2], [data[0], Longs(1, 1, 1, 1)], program.Values[4], upstream, default);
        ManagedLinearAlgebra.Run(source, inputs[2..], [data[2], data[3]], program.Values[5], batch, default);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(op, [program.Values[4], program.Values[5]],
            [upstream, batch], program.Values[6], new byte[batch.Length], default));
    }

    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Longs(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
