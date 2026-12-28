using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorStatusTests
{
    [Theory]
    [InlineData(TensorProperty.DeviceIndex)]
    [InlineData(TensorProperty.CudnnAcceptable)]
    [InlineData(TensorProperty.Distributed)]
    [InlineData(TensorProperty.OutputNumber)]
    [InlineData(TensorProperty.Version)]
    [InlineData(TensorProperty.Inference)]
    [InlineData(TensorProperty.ZeroTensor)]
    [InlineData(TensorProperty.RetainsGradient)]
    [InlineData(TensorProperty.Leaf)]
    [InlineData(TensorProperty.Pinned)]
    public void LiveFactsDoNotFollowAPlainShape(TensorProperty property)
    {
        Assert.Throws<NotSupportedException>(() => Describe(null).Read(property));
        var snapshot = Describe(new(false, true, false, false, 0, 4, false));
        Assert.False(snapshot.Read(property).IsVector);
    }

    [Fact]
    public void CountersNeverWrapOrAppearOnInferenceTensors()
    {
        foreach (var sample in new TensorStatus[]
                 { new(Inference: true, Version: 1), new(Version: 1), new(Inference: false, Version: -1),
                     new(Inference: false, Version: uint.MaxValue + 1L), new() })
            Assert.Throws<NotSupportedException>(() => Describe(sample).Read(TensorProperty.Version));
        Assert.Equal((long)uint.MaxValue, Describe(new(Inference: false, Version: uint.MaxValue))
            .Read(TensorProperty.Version).Scalar.Integer);
        Assert.Throws<NotSupportedException>(() => Describe(new(OutputNumber: -1)).Read(TensorProperty.OutputNumber));
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("data")]
    [InlineData("lift")]
    [InlineData("lift_fresh")]
    [InlineData("as_tensor")]
    [InlineData("detach")]
    public void AnAliasMustHaveOneImmediateOwner(string name)
    {
        var step = new FxStep(FxOp.Aten, 0, Call: new(name, "", [0], new()));
        var copy = Clone(1);
        Bind([step, copy], [2]);
        Assert.Throws<NotSupportedException>(() => Bind([step], [1]));
        Assert.Throws<NotSupportedException>(() => Bind([step, copy], [1, 2]));
        Assert.Throws<NotSupportedException>(() => Bind([step, copy, copy], [2, 3]));
    }

    [Fact]
    public void CopyOnWriteCannotChangeCallerStorage()
    {
        var copy = new FxStep(FxOp.Aten, 0, Call: new("_lazy_clone", "", [0], new()));
        Assert.Throws<NotSupportedException>(() => Bind([copy, Clone(1)], [2]));
        var local = new FxStep(FxOp.Aten, 1, Call: new("_lazy_clone", "", [1], new()));
        Bind([Clone(0), local, Clone(2)], [3]);
        Assert.Throws<NotSupportedException>(() => Bind([Clone(0), local, Clone(2)], [1, 3]));
    }

    [Fact]
    public void HostTransfersDoNotGrantHardwareOrAsynchronousExecution()
    {
        var schema = AtenOperations.Resolve("to", "device")!;
        var target = new AtenType("dtype", ScalarType.Float32);
        var host = new AtenText("device", "cpu");
        TensorSpec[] inputs = [new(ScalarType.Float32, [2])];
        foreach (string value in new[] { "cuda", "npu", "cpu:0", "meta" })
            Assert.Throws<InvalidDataException>(() =>
                AtenOperations.BindCall(schema, inputs, new(new AtenText("device", value), target), true));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(schema, inputs, new(host, target, new AtenFlag("non_blocking", true)), true));
    }

    [Fact]
    public void ScalarProjectionsBoundTheSourceAndPreserveDtype()
    {
        var source = new TensorMetadata(new(ScalarType.Int32, [32]), [1], 0);
        var wide = new TensorMetadata(new(ScalarType.Int32, [33]), [1], 0);
        var range = new TensorMetadata(new(ScalarType.Float32, [3]), [1], 0);
        var layout = new TensorMetadata(new(ScalarType.Int32, [3]), [2], 0);
        var result = TensorPredicates.Project(TensorProperty.IntegerList, source, new byte[128], default);
        Assert.Equal(32, result.Vector.Length);
        Assert.Throws<NotSupportedException>(() =>
            TensorPredicates.Project(TensorProperty.IntegerList, wide, new byte[132], default));
        Assert.Throws<NotSupportedException>(() =>
            TensorPredicates.Project(TensorProperty.IntegerList, range, new byte[12], default));
        Assert.Throws<NotSupportedException>(() =>
            TensorPredicates.Project(TensorProperty.IntegerList, layout, new byte[12], default));
        Assert.Throws<NotSupportedException>(() =>
            TensorPredicates.Project(TensorProperty.QuantizationParameters, range, new byte[11], default));
        Assert.Throws<OperationCanceledException>(() =>
            TensorPredicates.Project(TensorProperty.QuantizationParameters, range, new byte[12], new(true)));
    }

    private static TensorMetadata Describe(TensorStatus? status) =>
        new(new(ScalarType.Float32, [3, 5]), [5, 1], 0) { Status = status };
    private static FxStep Clone(int index) => new(FxOp.Aten, index, Call: new("clone", "", [index], new()));
    [Fact]
    public void ReplacementCannotEscapeOrChangePhysicalExtent()
    {
        var source = new FxStep(FxOp.Aten, 0, Call: new("set", "source_Tensor", [0, 1], new()));
        FxTensor[] inputs = [new(FxElementType.Float32, [2], new byte[8]), new(FxElementType.Float32, [2], new byte[8])];
        var region = new FxRegion(0, 2, [source, Clone(2)], [3]);
        _ = FxBinding.ForExecution(region, inputs, 1024, false, default);
        Assert.Throws<NotSupportedException>(() =>
            FxBinding.ForExecution(region with { Outputs = [2, 3] }, inputs, 1024, false, default));
        inputs[1] = new(FxElementType.Float32, [1, 2], new byte[8]);
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(region, inputs, 1024, false, default));
    }

    [Fact]
    public void TensorNarrowOnlyReadsAnExternalScalarInBounds()
    {
        var view = new FxStep(FxOp.Aten, 0, Call: new("narrow", "Tensor", [0, 1],
            new(new AtenInteger("dim", 0), new AtenInteger("length", 1))));
        var region = new FxRegion(0, 2, [view, Clone(2)], [3]);
        FxTensor[] inputs = [new(FxElementType.Float32, [2], new byte[8]), new(FxElementType.Int64, [], BitConverter.GetBytes(-2L))];
        _ = FxBinding.ForExecution(region, inputs, 1024, false, default);
        inputs[1] = inputs[1] with { Shape = [1] };
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(region, inputs, 1024, false, default));
        inputs[1] = new(FxElementType.Int64, [], BitConverter.GetBytes(-3L));
        Assert.Throws<InvalidDataException>(() => FxBinding.ForExecution(region, inputs, 1024, false, default));
    }

    private static void Bind(FxStep[] steps, int[] outputs) =>
        FxBinding.ForExecution(new(0, 1, steps, outputs), [new(FxElementType.Float32, [2], new byte[8])],
            1024, false, default);
}
