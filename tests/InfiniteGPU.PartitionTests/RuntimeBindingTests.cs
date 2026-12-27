using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class RuntimeBindingTests
{
    [Fact]
    public void CpuExtensionDoesNotClaimDirectMlOrUnregisteredTypes()
    {
        var runtime = RuntimeKernels.ForVersion(KernelRuntimeDto.CpuVersion);
        Assert.Same(RuntimeKernels.CpuExtension, runtime);
        OperatorKey key = new("", "BitCast", 26);
        Assert.Equal(KernelProviders.None, RuntimeKernels.Desktop.Providers(key, "T1", ScalarType.Float32));
        Assert.Equal(KernelProviders.Cpu, runtime.Providers(key, "T1", ScalarType.Float32));
        Assert.Equal(KernelProviders.None, runtime.Providers(key, "T1", ScalarType.Bool));
        Assert.Equal(KernelProviders.Cpu, runtime.Providers(new("", "MatMul", 13), "T", ScalarType.Float32));
        Assert.Equal(KernelProviders.None, runtime.Providers(key with { Version = 27 }, "T1", ScalarType.Float32));
    }

    private static ModelProto Unary(string operation, int input = 1, int output = 1)
    {
        var model = Model();
        model.OpsetImport[0].Version = 26;
        model.Graph.Input.Add(Tensor("x", input, "batch", 3));
        model.Graph.Node.Add(Op(operation, ["x"], "y"));
        model.Graph.Output.Add(Tensor("y", output, "batch", 3));
        return model;
    }

    [Theory]
    [InlineData("", 26, true)]
    [InlineData("ai.onnx", 26, true)]
    [InlineData("", 25, false)]
    [InlineData("extension", 26, false)]
    public void AnImportCanRequireCpuEvenWhenTheOperationIsOld(string domain, long version, bool cpu)
    {
        var model = Unary("Identity");
        model.OpsetImport[0].Version = version;
        model.OpsetImport[0].Domain = domain;
        using var stream = new MemoryStream(model.ToByteArray());
        var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
        Assert.Equal(GraphRequirements.Inspect(model), profile);
        Assert.Equal(cpu, profile?.CpuOnly == true);
        if (!cpu) return;
        Assert.True(KernelRuntimeDto.Current.Supports(profile!));
        Assert.True(profile!.AllowsPlacement(false, false));
        Assert.False(profile.AllowsPlacement(true, false));
        Assert.False(profile.AllowsPlacement(false, true));
        Assert.False((profile with { Operators = KernelProfileDto.Capture }).IsValid());
        Assert.False((KernelRuntimeDto.Current with { CpuExtension = null }).Supports(profile));
        Assert.True(KernelProfileDto.ForCapture(profile).CpuOnly);
    }

    [Fact]
    public void NestedRequirementsAreIndependentOfAttributeOrderAndProviderDomain()
    {
        var model = Unary("Identity");
        model.OpsetImport[0].Version = 22;
        var body = new GraphProto { Node = { Op("DeformConv", ["x", "w", "delta"], "nested") } };
        model.Graph.Node.Add(new NodeProto
        {
            OpType = "If", Input = { "condition" }, Output = { "z" },
            Attribute = { new AttributeProto { Name = "then_branch", G = body } }
        });
        Check(true);
        body.Node.Single().Domain = "com.microsoft";
        Check(false);
        model.Functions.Add(new FunctionProto { OpsetImport = { new OperatorSetIdProto { Version = 26 } } });
        Check(true);

        void Check(bool cpuOnly)
        {
            using var stream = new MemoryStream(model.ToByteArray());
            var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
            Assert.Equal(GraphRequirements.Inspect(model), profile);
            Assert.Equal(cpuOnly, profile!.CpuOnly);
        }
    }

    [Theory]
    [InlineData(1, 6)]
    [InlineData(11, 13)]
    [InlineData(16, 5)]
    [InlineData(2, 3)]
    public void ReinterpretingBitsDoesNotPropagateValuesOrChangeBytes(int source, int target)
    {
        var node = PortableKernels.Cast("", "a", "b", target);
        node.OpType = "BitCast";
        var key = new OperatorKey("", "BitCast", 26);
        var input = new TensorLayout(source, [2, 3], [1, 2], [3, 4]);
        var rule = OperatorShapes.Standard.Resolve(key);
        var output = rule(new ShapeCall(key, node, [input]), 0, null);
        Assert.Equal(target, output.ElementType);
        Assert.Equal(input.ByteCount, output.ByteCount);
        Assert.Equal(input.Dimensions, output.Dimensions);
        Assert.Null(output.Reals);
        Assert.Null(output.Integers);
        node.Attribute[0].I = target is 6 ? 7 : 6;
        Assert.Throws<InvalidOperationException>(() => rule(new ShapeCall(key, node, [input]), 0, null));
        node.Attribute[0].ClearI();
        Assert.Throws<InvalidOperationException>(() => rule(new ShapeCall(key, node, [input]), 0, null));
    }

    [Fact]
    public void BooleanBytesUseTheCanonicalCastOnlyInTheForwardDirection()
    {
        var model = Unary("BitCast", 9, 2);
        model.Graph.Node[0].Attribute.Add(PortableKernels.Cast("", "x", "y", 2).Attribute.Single());
        var admission = new ExecutionAdmission(model.ToByteArray(), 1024 * 1024, 1024, default);
        Assert.True(admission.RequiresExtendedCpu);
        Assert.Equal("Cast", ModelProto.Parser.ParseFrom(admission.Executable).Graph.Node.Single().OpType);
        Assert.Equal("BitCast", model.Graph.Node.Single().OpType);
        var key = new OperatorKey("", "BitCast", 26);
        var node = model.Graph.Node[0];
        node.Attribute[0].I = 9;
        Assert.Throws<InvalidOperationException>(() =>
            OperatorShapes.Standard.Resolve(key)(new ShapeCall(key, node, [new TensorLayout(2, [1])]), 0, null));
    }

    [Theory]
    [InlineData("CumSum")]
    [InlineData("CumProd")]
    public void AScanCannotCrossRowsOrUseAnUnverifiedAxis(string operation)
    {
        var model = Unary(operation);
        model.Graph.Node[0].Input.Add("axis");
        var axis = new TensorProto { Name = "axis", DataType = 7, Int64Data = { -1 } };
        model.Graph.Initializer.Add(axis);
        var feeds = new Dictionary<string, TensorLayout> { ["x"] = new(1, [5, 3]) };
        void Validate() => MicroBatches.Inspect(new OnnxGraph(model, feeds, new OnnxWeights(null), default), feeds, true);
        Validate();
        axis.Int64Data[0] = 0;
        Assert.Throws<NotSupportedException>(Validate);
        model.Graph.Initializer.Clear();
        model.Graph.Input.Add(Tensor("axis", 7));
        feeds.Add("axis", new(7, [], [1]));
        Assert.Throws<NotSupportedException>(Validate);
    }
}
