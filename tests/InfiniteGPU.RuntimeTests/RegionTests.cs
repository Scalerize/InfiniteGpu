using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Formats.HuggingFace;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RegionTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static float[] Read(byte[] data) => MemoryMarshal.Cast<byte, float>(data).ToArray();
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);

    [Fact]
    public void ThreeSourcesBindTheSameConvolutionAndActivation()
    {
        var native = new ImageLayer(ImageOperation.Convolution, "head", new(1, 2, 2),
            Kernel: new("head", KernelLayout.OutputInputSpatial, false), Stride: new(1, 1), Dilation: new(1, 1));
        var onnx = new NodeProto { OpType = "Conv", Input = { "x", "w" }, Output = { "y" } };
        var torch = TorchOperations.Convolution(2, 1, false, [1, 1], [0, 0], [1, 1]);
        var relu = TorchOperations.Tensor("relu", 1);
        byte[]? model = null;
        foreach (var op in new[] { OnnxOperations.Normalize(onnx, 18, 4), torch, ImageOperations.Normalize(native) })
        {
            var conv = Assert.IsType<Convolution>(op);
            var region = new Region([F(1, 1, 3, 3), F(1, 1, 2, 2)], [new(conv, [0, 1]), new(relu, [2])], [2, 3], 256);
            var bytes = RegionModel.Compile(region, default);
            model ??= bytes;
            Assert.Equal(model, bytes);
            var result = Cpu.Execute(region, [Floats(1, 2, 3, 4, 5, 6, 7, 8, 9), Floats(-1, -1, 1, 0)], default, default);
            Assert.Equal(new float[] { 1, 0, -2, -3 }, Read(result.Tensors[0]));
            Assert.Equal(new float[] { 1, 0, 0, 0 }, Read(result.Tensors[1]));
        }
    }

    [Fact]
    public void ActivationAttributesSurviveTheCommonGraphAndExecuteOnNegativeInputs()
    {
        var activation = new ActivationOperation(OperationKind.LeakyRelu, 0.125f);
        var region = new Region([F(3)], [new(activation, [0])], [1], 128);
        var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
        Assert.Equal(activation, OnnxOperations.Normalize(model.Graph.Node.Single(), 18, 1));
        var result = Cpu.Execute(region, [Floats(-8, 0, 3)], default, default);
        Assert.Equal(new float[] { -1, 0, 3 }, Read(result.Tensors.Single()));
        Assert.Throws<InvalidDataException>(() => new ActivationOperation(OperationKind.Celu, 0f));
        Assert.Throws<InvalidDataException>(() => new ActivationOperation(OperationKind.Mish, 1f));
    }

    [Fact]
    public void VariadicSumBroadcastsEveryArgumentAndGlobalPoolOnlyReducesSpatialAxes()
    {
        var region = new Region([F(1, 2, 1, 1), F(1, 1, 1, 2), F(1, 1, 2, 1)],
            [new(new TensorOperation(OperationKind.Sum), [0, 1, 2]),
             new(new TensorOperation(OperationKind.GlobalAveragePool), [3]),
             new(new TensorOperation(OperationKind.GlobalMaxPool), [3])], [4, 5], 256);
        var result = Cpu.Execute(region, [Floats(0, 10), Floats(1, 3), Floats(2, 6)], default, default);
        Assert.Equal(new float[] { 6, 16 }, Read(result.Tensors[0]));
        Assert.Equal(new float[] { 9, 19 }, Read(result.Tensors[1]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorOperation(OperationKind.PRelu), [F(1), F(2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorOperation(OperationKind.Sum), []));
    }

    private sealed class DirectMLFactAttribute : FactAttribute
    {
        public DirectMLFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is null)
                Skip = "Set INFINITEGPU_TEST_DML_ADAPTER to a verified Windows adapter index.";
        }
    }

    [DirectMLFact]
    [Trait("Hardware", "DirectML")]
    public void StrictDirectMLConvolutionMatchesCpu()
    {
        string adapter = Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER")!;
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
        var op = TorchOperations.Convolution(2, 1, false, [1, 1], [0, 0], [1, 1]);
        var model = new Region([F(1, 1, 3, 3), F(1, 1, 2, 2)],
            [new(op, [0, 1]), new(TorchOperations.Tensor("relu", 1), [2])], [3], 256);
        byte[][] data = [Floats(1, 2, 3, 4, 5, 6, 7, 8, 9), Floats(-1, -1, 1, 0)];
        var reference = Cpu.Execute(model, data, default, default);
        using var compiled = gpu.Compile(model, default);
        Assert.Equal(reference.Tensors[0], compiled.Run(data, default)[0]);
    }

    [Fact]
    public void TransferCostCanKeepTheWholeGraphOnCpu()
    {
        var missing = new MissingNpu();
        var region = new Region([F(2)], [new(new TensorOperation(OperationKind.Neg), [0]),
            new(new TensorOperation(OperationKind.Add), [0, 1])], [2], 64);
        RegionPlanner Plan(long transfer) => new([
            new(missing, 1024, r => r.Steps.Length == 1 ? new RegionCost(1, 0, transfer, 0, 0, 0) : null),
            new(OrtRegionBackend.Cpu(1), 1024, r => new RegionCost(10 * r.Steps.Length, 0, 0, 0, 0, 0))]);
        var expensive = Plan(100).Execute(region, [Floats(1, 4)], new(null, true), default);
        Assert.Equal(0, missing.Attempts);
        Assert.Equal(2, Assert.Single(expensive.Placements).StepCount);
        var unavailable = Plan(1).Execute(region, [Floats(1, 4)], new(null, true), default);
        Assert.Equal(1, missing.Attempts);
        Assert.Equal(missing.Target, Assert.Single(unavailable.Unavailable));
        Assert.Equal(expensive.Tensors[0], unavailable.Tensors[0]);
        Assert.Throws<NotSupportedException>(() =>
            Plan(1).Execute(region, [Floats(1, 4)], new(Processor.Npu, true), default));
    }

    [DirectMLFact]
    [Trait("Hardware", "DirectML")]
    public void ExecuteGpuAndCpuSlicesWithSharedValues()
    {
        var adapter = int.Parse(Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER")!,
            System.Globalization.CultureInfo.InvariantCulture);
        var program = new Region([F(1, 1, 3, 3), F(1, 1, 2, 2)],
            [new(new Convolution(2, 1, false, [], [], []), [0, 1]),
             new(new TensorOperation(OperationKind.Relu), [2]),
             new(new TensorOperation(OperationKind.Add), [2, 3]),
             new(new Reduction(OperationKind.ReduceSum, [], false), [4])], [5, 2, 4], 256);
        byte[][] data = [Floats(1, 2, 3, 4, 5, 6, 7, 8, 9), Floats(-1, -1, 1, 0)];
        var reference = Cpu.Execute(program, data, default, default);
        var planner = new RegionPlanner([
            new(OrtRegionBackend.DirectML(adapter), 4096,
                r => r.Steps.All(s => s.Operation.Kind is OperationKind.Conv or OperationKind.Relu)
                    ? new RegionCost(r.Steps.Length, 0, 1, 1, 0, 0) : null),
            new(OrtRegionBackend.Cpu(1), 4096, r => new RegionCost(10 * r.Steps.Length, 0, 0, 0, 0, 0))]);
        var actual = planner.Execute(program, data, new(null, true), default);
        Assert.Collection(actual.Placements,
            gpu => { Assert.Equal(Processor.Gpu, gpu.Target.Processor); Assert.Equal(2, gpu.StepCount); },
            cpu => { Assert.Equal(Processor.Cpu, cpu.Target.Processor); Assert.Equal(32, cpu.InputBytes); });
        for (int i = 0; i < reference.Tensors.Length; i++) Assert.Equal(reference.Tensors[i], actual.Tensors[i]);
    }

    [Fact]
    public void BroadcastReductionAndBranchExecuteInOneRegion()
    {
        var region = new Region([F(2, 2), F(2), F()],
            [new(TorchOperations.Tensor("mul", 2), [0, 1]), new(TorchOperations.Reduce("mean", [1], false), [3]),
             new(TorchOperations.Tensor("gt", 2), [4, 2]), new(TorchOperations.Tensor("where", 3), [5, 4, 2])],
            [4, 5, 6], 512);
        var result = Cpu.Execute(region, [Floats(1, 2, 3, 4), Floats(2, -1), Floats(.5f)], default, default);
        Assert.Equal(new float[] { 0, 1 }, Read(result.Tensors[0]));
        Assert.Equal(new byte[] { 0, 1 }, result.Tensors[1]);
        Assert.Equal(new float[] { .5f, 1 }, Read(result.Tensors[2]));
    }

    [Fact]
    public void NonSquareGroupedDilatedFilterWithAsymmetricPads()
    {
        var op = new Convolution(2, 2, true, [1, 2], [1, 0, 0, 1], [2, 1]);
        var region = new Region([F(1, 2, 2, 2), F(2, 1, 2, 1), F(2)], [new(op, [0, 1, 2])], [3], 1024);
        var value = Cpu.Execute(region, [Floats(1, 2, 3, 4, 5, 6, 7, 8), Floats(1, 2, 3, 4), Floats(1, 2)], default, default);
        Assert.Equal(new float[] { 7, 1, 30, 2 }, Read(value.Tensors[0]));
    }

    [Fact]
    public void RefuseMalformedOrAmbiguousRegionsBeforeAllocation()
    {
        var add = new TensorOperation(OperationKind.Add);
        Assert.Throws<InvalidDataException>(() => new Region([F(3), F(2)], [new(add, [0, 1])], [2], 100));
        Assert.Throws<InvalidDataException>(() => new Region([F(3)], [new(add, [0, 1])], [1], 100));
        Assert.Throws<InvalidDataException>(() => new Region([F(3)], [new(add, [0, 0])], [1], 23));
        Assert.Throws<InvalidDataException>(() => new Region([F(2, 2)],
            [new(new Reduction(OperationKind.ReduceSum, [-1, 1], true), [0])], [1], 128));
        Assert.Throws<InvalidDataException>(() => new Transpose([0, 0]));
        Assert.Throws<InvalidDataException>(() => new Convolution(2, 1, false, [0, 1], [], []));
        Assert.Throws<NotSupportedException>(() => TorchOperations.Tensor("add", 2, alpha: 7));
        var legacy = new NodeProto { OpType = "Softmax", Input = { "x" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(legacy, 11, 3));
        legacy.Domain = "private";
        Assert.Null(OnnxOperations.Normalize(legacy, 18, 3));
    }

    [Fact]
    public void OptionalDeviceMayFallBackButRequiredOrForbiddenPlacementCannot()
    {
        var missing = new MissingNpu();
        var runtime = new RegionRuntime([missing, OrtRegionBackend.Cpu(1)]);
        var region = new Region([F()], [new(new TensorOperation(OperationKind.Neg), [0])], [1], 32);
        var result = runtime.Execute(region, [Floats(2)], new(null, true), default);
        Assert.Equal(Processor.Cpu, result.Target.Processor);
        Assert.Equal(missing.Target, Assert.Single(result.Unavailable));
        Assert.Equal(-2, Read(result.Tensors[0])[0]);
        Assert.Throws<NotSupportedException>(() => runtime.Execute(region, [Floats(1)], new(Processor.Npu, true), default));
        Assert.Throws<NotSupportedException>(() => runtime.Execute(region, [Floats(1)], new(Processor.Npu, false), default));
        Assert.Throws<OperationCanceledException>(() => runtime.Execute(region, [Floats(1)], default, new(true)));
        Assert.Equal(2, missing.Attempts);
    }

    private sealed class MissingNpu : IRegionBackend
    {
        public ExecutionTarget Target => new(Processor.Npu, "unavailable");
        public int Attempts { get; private set; }
        public ICompiledRegion Compile(Region region, CancellationToken cancellation)
        {
            Attempts++;
            throw new RegionUnavailableException(Target);
        }
    }
}
