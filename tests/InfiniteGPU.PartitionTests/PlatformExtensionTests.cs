using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PlatformExtensionTests
{
    private const string Microsoft = "com.microsoft";

    [Fact]
    public void FusedMicrosoftProjectionAndStandardAttentionAgreeWithoutSharingAnInputContract()
    {
        var standard = AttentionModel(false);
        var fused = AttentionModel(true);
        var catalog = OperationCatalog.Standard;
        var portable = catalog.Onnx(new("ai.onnx", "Attention", 23))!;
        var extension = catalog.Onnx(new(Microsoft, "Attention", 1))!;
        Assert.False(portable.IsExtension);
        Assert.Equal(OperationKind.Attention, portable.Candidate);
        Assert.True(extension.IsExtension);
        Assert.Equal(new OperationSignature(Microsoft, "Attention", "1", ""), extension.Id);
        Assert.Null(extension.Candidate);
        Assert.IsType<Attention>(OnnxOperations.Normalize(standard.Graph.Node.Single(), 23, 4));
        Assert.Null(OnnxOperations.Normalize(fused.Graph.Node.Single(), 1, 3));
        Assert.Throws<ArgumentException>(() => new OperationCatalog(
            [new(new(Microsoft, "Attention", 1), PartitionRule.Pointwise)]));

        // The extension projects X to Q, K and V. Three concatenated identity matrices
        // make the arithmetic comparable while preserving the original fused signature.
        float[] x = [1, 0, 0, 1];
        float[] projection = [1, 0, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1];
        var admitted = new ExecutionAdmission(fused.ToByteArray(), 1 << 20, 65536, default);
        Assert.Equal(Microsoft, Parser.Deserialize(admitted.Executable).Graph.Node.Single().Domain);
        var projected = Inference.Run(admitted.Executable,
            [Input("x", x, 1, 2, 2), Input("w", projection, 2, 6), Input("b", new float[6], 6)])["y"].AsTensor<float>();
        var direct = Inference.Run(standard.ToByteArray(),
            [Input("q", x, 1, 1, 2, 2), Input("k", x, 1, 1, 2, 2), Input("v", x, 1, 1, 2, 2)])["y"].AsTensor<float>();
        Assert.Equal(new[] { 1, 2, 2 }, projected.Dimensions.ToArray());
        Assert.Equal(new[] { 1, 1, 2, 2 }, direct.Dimensions.ToArray());
        double p = 1 / (1 + Math.Exp(-1 / Math.Sqrt(2)));
        double[] expected = [p, 1 - p, 1 - p, p];
        foreach (var values in new[] { direct.ToArray(), projected.ToArray() })
            for (int i = 0; i < expected.Length; i++)
                Assert.InRange(Math.Abs(expected[i] - values[i]), 0, 1e-6);
    }

    [Fact]
    public void DesktopRequiresTheMatchingVersionCapabilityTypeAndRuntimeForItsFusedKernel()
    {
        var required = Assert.IsType<KernelProfileDto>(KernelPlacement.Inspect(AttentionModel(true).ToByteArray(), false, default));
        Assert.Equal(KernelProfileDto.Revision, required.Version);
        Assert.NotEqual(0, required.Operators & KernelProfileDto.Attention);
        Assert.NotEqual(0, required.Types & (1 << 1));
        var engine = KernelRuntimeDto.Current;
        Assert.True(engine.Supports(required));
        Assert.False((engine with { Runtime = "0.0.0" }).Supports(required));
        Assert.False((engine with { CpuExtension = null }).Supports(required));
        Assert.False((engine with { Profile = engine.Profile with
            { Operators = engine.Profile.Operators & ~KernelProfileDto.Attention } }).Supports(required));
        Assert.False((engine with { Profile = engine.Profile with { Types = 0 } }).Supports(required));

        static SubtaskDto Grant(KernelProfileDto profile) => new()
        {
            ExecutionSpec = new() { KernelProfile = profile, RunMode = "inference" },
            ResourceRequirements = new()
        };
        KernelPlacement.VerifyGrant(Grant(required));
        var future = required with { Version = required.Version + 1 };
        Assert.False(engine.Supports(future));
        Assert.Throws<NotSupportedException>(() => KernelPlacement.VerifyGrant(Grant(future)));
    }

    [Fact]
    public void TheMicrosoftDomainCannotInheritAnOpsetOrAcceptAnUnknownRevision()
    {
        var source = AttentionModel(true);
        var declaration = source.OpsetImport[1];
        foreach (long version in new long[] { 0, 2, long.MaxValue })
        {
            declaration.Version = version;
            var bytes = source.ToByteArray();
            Assert.Throws<NotSupportedException>(() => KernelPlacement.Inspect(bytes, false, default));
            Assert.Throws<NotSupportedException>(() => GraphRequirements.Inspect(source));
            Assert.Throws<NotSupportedException>(() => new ExecutionAdmission(bytes, 1 << 20, 65536, default));
            Assert.Throws<NotSupportedException>(() => new OnnxGraph(source,
                new Dictionary<string, TensorLayout>(), new(null), default));
        }
        source.OpsetImport.RemoveAt(1);
        Assert.Throws<NotSupportedException>(() =>
            new ExecutionAdmission(source.ToByteArray(), 1 << 20, 65536, default));
        Assert.Throws<NotSupportedException>(() => new OnnxGraph(source,
            new Dictionary<string, TensorLayout>(), new(null), default));
    }

    [Fact]
    public void AmbiguousDomainImportsAndFutureFunctionOpsetsAreRejectedDuringInspection()
    {
        var source = AttentionModel(true);
        source.OpsetImport.Add(source.OpsetImport[1].Clone());
        Reject();
        source.OpsetImport.RemoveAt(2);
        source.Functions.Add(new FunctionProto { OpsetImport = { new OperatorSetIdProto { Domain = Microsoft, Version = 2 } } });
        Reject();
        void Reject()
        {
            Assert.Throws<NotSupportedException>(() => KernelPlacement.Inspect(source.ToByteArray(), false, default));
            Assert.Throws<NotSupportedException>(() => GraphRequirements.Inspect(source));
        }
    }

    [Theory]
    [InlineData("LayerNormalization")]
    [InlineData("SimplifiedLayerNormalization")]
    [InlineData("RotaryEmbedding")]
    public void EachMicrosoftKernelRequiresAVersionedRuntimeProfile(string name)
    {
        // Inspect only the declared capability. Actual operand binding is done by the worker.
        var model = AttentionModel(true);
        model.Graph.Node.Single().OpType = name;
        var required = Assert.IsType<KernelProfileDto>(KernelPlacement.Inspect(model.ToByteArray(), false, default));
        Assert.Equal(KernelProfileDto.SpecializedShapes, required.Operators);
        Assert.Equal(required, GraphRequirements.Inspect(model));
        Assert.True(KernelRuntimeDto.Current.Supports(required));
    }

    [Fact]
    public void EveryBuiltInMicrosoftExtensionHasAnAdmissionRuleAtItsRegisteredRevision()
    {
        var extensions = OperationCatalog.Standard.Enumerate().Where(c => c.Id.Domain == Microsoft).ToArray();
        Assert.NotEmpty(extensions);
        foreach (var contract in extensions)
        {
            var node = new NodeProto { Domain = Microsoft, OpType = contract.Id.Name, Output = { "y" } };
            Assert.True(contract.IsExtension);
            Assert.Equal("1", contract.Id.Revision);
            Assert.NotEqual(0, GraphRequirements.MicrosoftFeatures(node.OpType));
            OperatorAdmission.CheckOperator(node, 1);
            Assert.Throws<NotSupportedException>(() => OperatorAdmission.CheckOperator(node, 2));
            Assert.Throws<NotSupportedException>(() => OperatorAdmission.CheckOperator(node));
        }
    }

    [Fact]
    public void AnAttentionShapedExtensionCannotBorrowAStandardKernelOrAnotherHostsRegistration()
    {
        const string custom = "test.device";
        var host = new OperationCatalog(
        [
            new(new(custom, "Attention", 2), PartitionRule.Whole, OperatorEffects.Opaque),
            new(new(custom, "Attention", 5), PartitionRule.Whole, OperatorEffects.State)
        ]);
        Assert.Null(host.Onnx(new(custom, "Attention", 1)));
        var first = host.Onnx(new(custom, "Attention", 4))!;
        var second = host.Onnx(new(custom, "Attention", 5))!;
        Assert.Equal("2", first.Id.Revision);
        Assert.Equal(OperatorEffects.Opaque, first.Effects);
        Assert.Equal(OperatorEffects.State, second.Effects);
        Assert.Null(OperationCatalog.Standard.Onnx(new(custom, "Attention", 5)));
        var source = AttentionModel(false);
        source.Graph.Node.Single().Domain = custom;
        source.OpsetImport.Add(new OperatorSetIdProto { Domain = custom, Version = 23 });
        Assert.Null(OnnxOperations.Normalize(source.Graph.Node.Single(), 23, 4));
        Assert.Throws<NotSupportedException>(() =>
            new ExecutionAdmission(source.ToByteArray(), 1 << 20, 65536, default));
    }

    private static ModelProto AttentionModel(bool microsoft)
    {
        var model = Model("attention");
        var graph = model.Graph;
        if (microsoft)
        {
            model.OpsetImport.Add(new OperatorSetIdProto { Domain = Microsoft, Version = 1 });
            graph.Input.Add(Tensor("x", 1, 1, 2, 2));
            graph.Input.Add(Tensor("w", 1, 2, 6));
            graph.Input.Add(Tensor("b", 1, 6));
            var node = Op("Attention", ["x", "w", "b"], "y");
            node.Domain = Microsoft;
            node.Attribute.Add(new AttributeProto { Name = "num_heads", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
            graph.Node.Add(node);
            graph.Output.Add(Tensor("y", 1, 1, 2, 2));
        }
        else
        {
            model.OpsetImport[0].Version = 23;
            foreach (string name in new[] { "q", "k", "v" }) graph.Input.Add(Tensor(name, 1, 1, 1, 2, 2));
            graph.Node.Add(Op("Attention", ["q", "k", "v"], "y"));
            graph.Output.Add(Tensor("y", 1, 1, 1, 2, 2));
        }
        return model;
    }
}
