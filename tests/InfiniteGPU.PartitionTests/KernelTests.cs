using System.Buffers.Binary;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class KernelTests
{
    [Fact]
    public void PortableComputeHasNoNativeEntryPointsOrDesktopDependencies()
    {
        var portable = new[]
        {
            typeof(InfiniteGPU.Compute.Execution.ProcessBudget).Assembly,
            typeof(OperatorKey).Assembly,
            typeof(InfiniteGPU.Runtime.TensorRegion).Assembly,
            typeof(CaptureManifest).Assembly
        };
        foreach (var library in portable)
        {
            Assert.DoesNotContain(library.GetReferencedAssemblies(), reference =>
                reference.Name is "InfiniteGPU.Desktop" or "InfiniteGPU.Isolation.Worker" or
                    "InfiniteGPU.Runtime.Windows" or "InfiniteGPU.Runtime.Dxgi" or "Microsoft.WinUI" or
                    "Microsoft.ML.OnnxRuntime" or "TorchSharp" or "Microsoft.WindowsAppRuntime");
            foreach (var type in library.DefinedTypes)
                Assert.DoesNotContain(type.DeclaredMethods, method =>
                    (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0);
        }
    }

    private sealed class ObservedKernels(IRuntimeKernels kernels) : IRuntimeKernels
    {
        public string RuntimeVersion => kernels.RuntimeVersion;
        public int Lookups { get; private set; }

        public KernelProviders Providers(OperatorKey schema, string typeParameter, ScalarType type)
        {
            Lookups++;
            return kernels.Providers(schema, typeParameter, type);
        }
    }

    [Theory]
    [InlineData("1.23.2")]
    [InlineData("1.24.4")]
    public void PortableHostUsesItsCatalogForPlanningAndAdmission(string version)
    {
        var catalog = new ObservedKernels(RuntimeKernels.ForVersion(version));
        var size = new OnnxSizeService(catalog);
        var partitioner = new OnnxPartitionerService(Parser, size);
        var model = Projection();
        var input = Input("input", new float[128], 4, 32);
        const long memory = 128L << 20;
        var plan = partitioner.PartitionModel(model, [input], memory);
        Assert.True(catalog.Lookups > 0);
        var analysis = Assert.Single(plan.Nodes).Analysis;
        Assert.NotNull(analysis);
        Assert.Same(catalog, analysis.Target);
        var feeds = TensorLayout.ReadInputs([input]);
        var split = MicroBatches.Inspect(analysis, feeds, canReplicate: true, token: default);
        var (batch, _) = split.Partition(2, default);
        Assert.Same(catalog, batch.Target);
        int lookups = catalog.Lookups;
        var admission = new ExecutionAdmission(model.ToByteArray(), memory, 8 << 20, default, catalog);
        admission.Verify([input], default);
        Assert.True(catalog.Lookups > lookups);
    }

    [Fact]
    public void PortableGraphHasNoDeviceRuntimeOrClientDependencies()
    {
        var graph = typeof(OnnxGraph).Assembly;
        Assert.Same(graph, typeof(OnnxParsingService).Assembly);
        Assert.Same(graph, typeof(GraphPlanner).Assembly);
        Assert.NotSame(graph, typeof(ExecutionAdmission).Assembly);
        foreach (var reference in graph.GetReferencedAssemblies())
        {
            string name = reference.Name!;
            Assert.True(name.StartsWith("System.", StringComparison.Ordinal) ||
                name is "System" or "netstandard" or "Google.Protobuf" or "InfiniteGPU.Compute" or
                    "InfiniteGPU.Operators" or "InfiniteGPU.Formats.Checkpoints" or "InfiniteGPU.Formats.PyTorch" or
                    "InfiniteGPU.Formats.Media" or "InfiniteGPU.Formats.Tokenizers" or "InfiniteGPU.Formats.HuggingFace" or
                    "InfiniteGPU.Formats.Onnx" or "InfiniteGPU.Runtime" or "InfiniteGPU.ModelContracts", name);
        }
    }

    [Theory]
    [InlineData("1.23.2")]
    [InlineData("1.24.4")]
    public void RegistrationIsForTheResolvedSchemaAndTypeVariable(string version)
    {
        var runtime = RuntimeKernels.ForVersion(version);
        var schema = LibrarySchemas.Standard.Onnx(OperatorKey.Onnx("ai.onnx", "MatMul", 21))!;
        Assert.Equal(13, schema.Since);
        var key = new OperatorKey("", "MatMul", schema.Since!.Value);
        Assert.Equal(KernelProviders.Cpu | KernelProviders.DirectMl, runtime.Providers(key, "T", ScalarType.Float32));
        Assert.Equal(KernelProviders.None, runtime.Providers(key with { Version = 14 }, "T", ScalarType.Float32));
        Assert.Equal(KernelProviders.None, runtime.Providers(key, "T", ScalarType.BFloat16));
        Assert.Equal(KernelProviders.None, runtime.Providers(key, "other", ScalarType.Float32));
        Assert.Equal(KernelProviders.None, runtime.Providers(key with { Domain = "private" }, "T", ScalarType.Float32));
        Assert.True(runtime.Providers(new("", "Cast", 13), "T1", ScalarType.BFloat16).HasFlag(KernelProviders.Cpu));
        var rule = new KernelPrecision(runtime);
        Assert.Equal(ScalarType.Float32, rule.ComputeType(schema, "T", ScalarType.BFloat16));
        Assert.Equal(ScalarType.Float16, rule.ComputeType(schema, "T", ScalarType.Float16));
        Assert.Equal(ScalarType.BFloat16, rule.ComputeType(schema with { Mutable = true }, "T", ScalarType.BFloat16));
        Assert.Equal(ScalarType.BFloat16, rule.ComputeType(schema with { Since = 32 }, "T", ScalarType.BFloat16));
        Assert.Throws<NotSupportedException>(() => RuntimeKernels.ForVersion("future"));
    }

    [Fact]
    public void BudgetAccountsForGcAndMachinePressureSeparately()
    {
        Assert.Equal(400, StageBudget.LocalAllowance(600, 100, 14000, 11000));
        Assert.Equal(160, StageBudget.LocalAllowance(600, 100, 14000, 13800));
        Assert.Equal(240, StageBudget.LocalAllowance(1000, 100, 900, 700));
        Assert.Throws<InsufficientMemoryException>(() => StageBudget.LocalAllowance(600, 600, 14000, 1000));
        Assert.Throws<InsufficientMemoryException>(() => StageBudget.LocalAllowance(600, 100, 14000, 14100));
    }

    private static ModelProto Projection()
    {
        var model = Model("precision");
        var graph = model.Graph;
        graph.Input.Add(Tensor("input", 1, "batch", 32));
        graph.Node.Add(PortableKernels.Cast("", "input", "__ig_precision_0", 16));
        var bytes = new byte[32 * 32 * 2];
        for (int i = 0; i < 32; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(66 * i), 0x3fc0); // 1.5
        graph.Initializer.Add(new TensorProto
        {
            Name = "filter", DataType = 16, Dims = { 32, 32 }, RawData = ByteString.CopyFrom(bytes)
        });
        graph.Node.Add(Op("MatMul", ["__ig_precision_0", "filter"], "hidden"));
        graph.Node.Add(Op("Add", ["hidden", "hidden"], "twice"));
        graph.Node.Add(Op("Greater", ["twice", "hidden"], "choose"));
        graph.Node.Add(Op("Where", ["choose", "twice", "hidden"], "out"));
        graph.Node.Add(PortableKernels.Cast("", "out", "score", 1));
        graph.Output.Add(Tensor("score", 1, "batch", 32));
        return model;
    }

    private static float Nearest(float x)
    {
        uint bits = BitConverter.SingleToUInt32Bits(x);
        return BitConverter.UInt32BitsToSingle((bits + 0x7fff + ((bits >> 16) & 1)) & 0xffff0000);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void PreserveRoundingAtBoundariesMasksAndStageEstimates(bool tensor, int requested)
    {
        var source = Projection();
        var original = source.ToByteArray();
        var model = PortableKernels.Lower(source, default);
        Assert.Equal(original, source.ToByteArray());
        Assert.Same(source.Graph.Initializer[0], model.Graph.Initializer[0]);
        Assert.Same(model, PortableKernels.Lower(model, default));
        Assert.Equal(12, model.Graph.Node.Count(n => n.OpType == "Cast"));
        var add = model.Graph.Node.Single(n => n.OpType == "Add");
        Assert.Equal(add.Input[0], add.Input[1]);
        Assert.Equal("choose", model.Graph.Node.Single(n => n.OpType == "Greater").Output[0]);
        Assert.Equal("choose", model.Graph.Node.Single(n => n.OpType == "Where").Input[0]);
        var data = Enumerable.Range(0, 96).Select(i => (i % 2 == 0 ? -1 : 1) * (257 + 2 * i) / 256f).ToArray();
        var feeds = new[] { Input("input", data, 3, 32) };
        var admission = new ExecutionAdmission(original, 1 << 20, 1 << 20, default);
        Assert.Equal(model.ToByteArray(), admission.Executable);
        long peak = admission.Verify(feeds, default);
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(original, peak - 1, 1 << 20, default).Verify(feeds, default));
        var stages = Compiler.CompileSource(original, feeds, 0, null, requested, default, 1,
            [new(1 << 20, 1L << 30)], null, tensorParallel: tensor).ToArray();
        if (tensor)
        {
            // There are also preparation and gathering stages around the independent workers.
            Assert.Contains(stages.GroupBy(s => string.Join(",", s.PredecessorIndices)), g => g.Count() >= 2);
            Assert.Contains(stages, s => s.PredecessorIndices.Count >= 2);
        }
        else Assert.Equal(requested, stages.Length);
        var output = Inference.Compare(admission.Executable, stages, feeds)["score"].AsTensor<float>();
        Assert.Equal(data.Select(x => Nearest(Nearest(x) * 1.5f)).Select(x => x > 0 ? 2 * x : x), output.ToArray());
    }

    [Fact]
    public void StreamedAndInMemoryInspectionsNegotiateTheSameGraphSemantics()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("input", 1, 4));
        graph.Output.Add(Tensor("output", 7, 4));
        graph.Node.Add(PortableKernels.Cast("", "input", "output", 7));

        KernelProfileDto? Inspect()
        {
            using var stream = new MemoryStream(model.ToByteArray());
            var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
            Assert.Equal(Parser.GetInputOutputNames(model).KernelProfile, profile);
            return profile;
        }

        Assert.Null(Inspect());
        model.MetadataProps.Add(new StringStringEntryProto { Key = OnnxConstraints.RelationsKey, Value = "[]" });
        var flags = KernelProfileDto.ShapeConstraints;
        var required = new KernelProfileDto(1, flags, 1 << 1 | 1 << 7);
        Assert.Equal(required, Inspect());
        var conditional = Op("If", ["condition"], "choice");
        conditional.Attribute.Add(new AttributeProto { Name = "then_branch", G = new GraphProto
        {
            Node = { PortableKernels.Cast("", "input", "hidden", 16), Op("Attention", ["hidden"], "result") }
        } });
        graph.Node.Add(conditional);
        flags |= KernelProfileDto.BFloat16 | KernelProfileDto.Attention | KernelProfileDto.ControlFlow;
        Assert.Equal(required with { Operators = flags }, Inspect());
        model.Functions.Add(new FunctionProto { Name = "custom", Node = { Op("SequenceAt", ["xs", "i"], "out") } });
        flags |= KernelProfileDto.LocalFunctions | KernelProfileDto.DenseSequences;
        Assert.Equal(required with { Operators = flags }, Inspect());
        Assert.True(KernelRuntimeDto.Current.Supports(Inspect()!));
        Assert.False(KernelRuntimeDto.Current.Supports(required with { Operators = 0 }));
        for (int type = -1; type <= 64; type++)
            Assert.Equal(type is >= 1 and <= 7 or >= 9 and <= 13 or 16, KernelProfileDto.CanTransfer(type));
    }

    [Fact]
    public void UnknownCallsOlderSchemasAndMixedVariablesStayUnchanged()
    {
        var model = Projection();
        model.OpsetImport[0].Version = 12;
        Assert.Same(model, PortableKernels.Lower(model, default));
        model.OpsetImport[0].Version = 17;
        while (model.Graph.Node.Count > 2) model.Graph.Node.RemoveAt(2);
        var op = model.Graph.Node[1];
        op.Domain = "new.external";
        Assert.Same(model, PortableKernels.Lower(model, default));
        op.Domain = "";
        op.Input[0] = "input";
        Assert.Same(model, PortableKernels.Lower(model, default));
        Assert.Throws<OperationCanceledException>(() => PortableKernels.Lower(model, new(true)));
    }

    [Fact]
    public void CapturedBfloatAndCarriedStateAreLoweredInsideTheLoop()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 2));
        graph.Initializer.Add(new TensorProto { Name = "count", DataType = 7, Int64Data = { 3 } });
        graph.Node.Add(PortableKernels.Cast("", "x", "delta", 16));
        var body = new GraphProto
        {
            Name = "step",
            Input = { Tensor("i", 7), Tensor("condition", 9), Tensor("state", 16, 2) },
            Output = { Tensor("keep", 9), Tensor("next", 16, 2) },
            Node = { Op("Identity", ["condition"], "keep"), Op("Add", ["state", "delta"], "next") }
        };
        var loop = Op("Loop", ["count", "", "delta"], "result");
        loop.Attribute.Add(new AttributeProto { Name = "body", Type = AttributeProto.Types.AttributeType.Graph, G = body });
        graph.Node.Add(loop);
        graph.Node.Add(PortableKernels.Cast("", "result", "score", 1));
        graph.Output.Add(Tensor("score", 1, 2));
        var admission = new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1 << 20, default);
        var inputs = new[] { Input("x", new[] { -3f, 4f }, 2) };
        admission.Verify(inputs, default);
        Assert.Equal(2, body.Node.Count);
        Assert.Equal(5, Parser.Deserialize(admission.Executable).Graph.Node[1].Attribute[0].G.Node.Count);
        var stages = Compiler.Compile(model.ToByteArray(), inputs, 1 << 20, 2);
        var actual = Inference.Compare(admission.Executable, stages, inputs);
        Assert.Equal(new[] { -12f, 16f }, actual["score"].AsTensor<float>().ToArray());
    }
}
