using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.Onnx.Graph;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ControlFlowTests(ITestOutputHelper log)
{
    private const int Budget = 1 << 20;
    private static readonly float[] Seed = [2, -3, 5];
    private static readonly float[] Shift = [-4, 2, 1];
    private static readonly float[] Sequence = [1, 4, -2, 7, -3, 2];

    [Fact]
    public void EveryControlRevisionAgreesWithOriginalOrtAndScalarReference()
    {
        var proof = new SignatureEvidence();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        int signatures = 0;
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (schema.Domain != "" || schema.Name is not ("If" or "Loop" or "Scan")) continue;
            proof.Verify(schema, () =>
            {
                var kind = Assert.IsType<OperationKind>(OnnxOperations.Kind(schema));
                Assert.True(ControlFlow.Supports(kind));
                var runtime = proof.For(schema);
                int opset = Math.Max(OnnxOperations.MinimumOpset, schema.Since!.Value);
                for (int sample = 0; sample < 2; ++sample)
                {
                    log.WriteLine("{0}@{1} model opset {2} sample {3}", kind, schema.Since, opset, sample);
                    bool second = sample != 0;
                    var model = Source(kind, opset, second);
                    var binding = Bind(model, schema, kind);
                    var data = Data(kind, second);
                    var original = OnnxRevisionTests.RunOriginal(model, binding.Program, data, options);
                    var expected = Reference(kind, second);
                    Assert.Equal(expected, original);
                    var result = runtime.Execute(binding.Program, data, default, default);
                    Assert.Equal(expected, Assert.Single(result.Tensors));
                    Assert.Equal(Processor.Cpu, result.Target.Processor);
                }
            });
            signatures++;
        }
        Assert.Equal(27, signatures);
        proof.Complete(nameof(ControlFlowTests));
    }

    [Fact]
    public void OneCapturedWeightIsSharedAndTheCacheRetainsProgramsOnly()
    {
        var source = Source(OperationKind.If, 18, false);
        source.Graph.Input.RemoveAt(2);
        source.Graph.Initializer.Add(new TensorProto
        {
            Name = "b", DataType = 1, Dims = { 3 }, FloatData = { Shift }
        });
        var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(Inspect(source), Budget, default));
        Assert.Equal(["cond", "a", "b"], binding.Inputs.Select(e => e.Name));
        Assert.Equal(ValueRole.Parameter, binding.Program.InputRoles[2]);
        var bound = Assert.Single(binding.Program.Steps);
        Assert.Equal([0, 1, 2, 2], bound.Inputs.ToArray());
        var operation = Assert.IsType<ControlFlow>(bound.Operation);
        Assert.Equal([0, 0], Assert.Single(operation.Alternative!.Steps).Inputs.ToArray());
        using var cache = new OrtRegionSession(OrtRegionBackend.Cpu(1), 2, Budget);
        var executor = new RegionRuntime([cache]);
        foreach (bool second in new[] { false, true })
        {
            var data = Data(OperationKind.If, second);
            Assert.Equal(Reference(OperationKind.If, second),
                Assert.Single(executor.Execute(binding.Program, data, default, default).Tensors));
        }
        Assert.Equal(1, cache.CacheHits);
        source.Graph.Node[0].Attribute[1].G.Node[0].OpType = "Sub";
        var changed = Assert.IsType<RegionBinding>(RegionBinding.TryBind(Inspect(source), Budget, default));
        Assert.Equal(Bytes([0, 0, 0]), Assert.Single(executor.Execute(changed.Program,
            Data(OperationKind.If, true), default, default).Tensors));
        Assert.Equal(1, cache.CacheHits);
        Assert.Equal(2, cache.CachedPrograms);
        cache.Trim();
        Assert.Equal(0, cache.CachedPrograms);
    }

    [Fact]
    public void SyntheticControlsCannotGrantAnAcceleratorToOtherBodies()
    {
        var gpu = new NoCompile(Processor.Gpu);
        var npu = new NoCompile(Processor.Npu);
        foreach (var kind in new[] { OperationKind.If, OperationKind.Loop, OperationKind.Scan })
        {
            var sample = ControlProbe.Build(kind, 8);
            var calibration = RegionCalibration.Measure(
                [new(gpu, Budget), new(npu, Budget), new(OrtRegionBackend.Cpu(1), Budget)],
                new(null, true), default, sample);
            Assert.Equal(2, calibration.Measurements.Length);
            Assert.All(calibration.Measurements, result =>
            {
                Assert.Equal(Processor.Cpu, result.Target.Processor);
                Assert.Equal(ProbeStatus.Verified, result.Status);
            });
        }
    }

    private sealed class NoCompile(Processor processor) : IRegionBackend
    {
        public ExecutionTarget Target => new(processor, "NoControlProof");
        public ICompiledRegion Compile(Region graph, CancellationToken token) =>
            throw new InvalidOperationException("The hardware is not qualified for a control.");
    }

    [Fact]
    public void BodyCannotEscapeScopeOrRelaxAnImmutableBound()
    {
        var unknown = Source(OperationKind.If, 18, false);
        unknown.Graph.Node[0].Attribute[0].G.Node[0].Input[0] = "unknown";
        Assert.Throws<InvalidOperationException>(() => Inspect(unknown));

        var nested = Source(OperationKind.If, 18, false);
        var arm = nested.Graph.Node[0].Attribute[1].G;
        arm.Node[0].OpType = "Div";
        Assert.False(CanBind(nested));
        arm.Node[0].OpType = "Add";
        arm.Initializer.Add(new TensorProto { Name = "unused", DataType = 1, FloatData = { 1 } });
        Assert.False(CanBind(nested));

        var model = Source(OperationKind.Loop, 18, false);
        var count = model.Graph.Initializer.Single();
        count.Int64Data[0] = 4097;
        Assert.False(CanBind(model));
        count.Int64Data[0] = 4096;
        Assert.True(CanBind(model));
        model.Graph.Input.Add(new TensorLayout(7, []).AsBoundary(count.Name));
        Assert.False(CanBind(model));
        model.Graph.Initializer.Clear();
        Assert.False(CanBind(model));

        var scan = Source(OperationKind.Scan, 18, true);
        scan.Graph.Node[0].Attribute.Single(a => a.Name == "scan_input_directions").Ints[0] = 2;
        Assert.False(CanBind(scan));
        scan = Source(OperationKind.Scan, 8, false);
        scan.Graph.Node[0].Input[0] = "length";
        var length = new TensorLayout(7, [1]).AsBoundary("length");
        length.Type.TensorType.Shape.Dim[0].DimValue = 1;
        scan.Graph.Input.Add(length);
        Assert.False(CanBind(scan));
    }

    [Fact]
    public void TheFirstFalseBodyPredicateStopsTheLoopWithoutReplayingTheState()
    {
        var source = Source(OperationKind.Loop, 18, false);
        source.Graph.Input.Add(Bool("again"));
        source.Graph.Node[0].Attribute.Single().G.Node[0].Input[0] = "again";
        var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(Inspect(source), Budget, default));
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var executor = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (byte repeat in new byte[] { 0, 1 })
        {
            byte[][] inputs = [Bytes(Seed), Bytes(Shift), [repeat]];
            var original = OnnxRevisionTests.RunOriginal(source, binding.Program, inputs, options);
            Assert.Equal(repeat == 0 ? Bytes([-2, -1, 6]) : Reference(OperationKind.Loop, false), original);
            Assert.Equal(original, Assert.Single(executor.Execute(binding.Program, inputs, default, default).Tensors));
        }
    }

    [Fact]
    public void LoopWithZeroIterationsReturnsTheInitialState()
    {
        var model = Source(OperationKind.Loop, 18, false);
        model.Graph.Initializer.Single().Int64Data[0] = 0;
        var graph = Inspect(model);
        var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, Budget, default));
        var data = Data(OperationKind.Loop, false);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        Assert.Equal(Bytes(Seed), OnnxRevisionTests.RunOriginal(model, binding.Program, data, options));
        var executor = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(Bytes(Seed), Assert.Single(executor.Execute(binding.Program, data, default, default).Tensors));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => RegionBinding.TryBind(graph, Budget, stop.Token));
        Assert.Throws<OperationCanceledException>(() => RegionModel.Build(binding.Program, stop.Token));
    }

    [Fact]
    public void AxisAndDirectionAreAppliedWithoutChangingTheCarriedStateShape()
    {
        var model = Source(OperationKind.Scan, 18, true);
        model.Graph.Input[1] = F("b", 3, 2);
        model.Graph.Node[0].Attribute.Add(new AttributeProto
        {
            Name = "scan_input_axes", Type = AttributeKind.Ints, Ints = { -1 }
        });
        var graph = Inspect(model);
        var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, Budget, default));
        var data = new[] { Bytes(Seed), Bytes([1, 7, 4, -3, -2, 2]) };
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var original = OnnxRevisionTests.RunOriginal(model, binding.Program, data, options);
        var executor = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(Reference(OperationKind.Scan, true), original);
        Assert.Equal(original, Assert.Single(executor.Execute(binding.Program, data, default, default).Tensors));
    }

    internal static void CheckBinding(LibrarySchema schema, OperationKind kind)
    {
        var model = Source(kind, Math.Max(OnnxOperations.MinimumOpset, schema.Since!.Value), false);
        _ = Bind(model, schema, kind);
        var node = model.Graph.Node.Single();
        Assert.Null(OnnxOperations.Normalize(node, model.OpsetImport[0].Version, 1));
        node.Attribute.Add(new AttributeProto { Name = "unknown", Type = AttributeKind.Int, I = 1 });
        Assert.False(CanBind(model));
    }

    private static OnnxGraph Inspect(ModelProto model) =>
        new(model, new Dictionary<string, TensorLayout>(), new(null), default);

    private static bool CanBind(ModelProto model)
    {
        try { return RegionBinding.TryBind(Inspect(model), Budget, default) != null; }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return false; }
    }

    private static RegionBinding Bind(ModelProto model, LibrarySchema schema, OperationKind kind)
    {
        var graph = Inspect(model);
        var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, Budget, default));
        Assert.Equal(model.Graph.Input.Select(input => input.Name), binding.Inputs.Select(input => input.Name));
        var step = Assert.Single(binding.Program.Steps);
        Assert.Same(schema, step.Contract!.Schema);
        Assert.Equal(PartitionRule.Whole, step.Contract.Partition);
        Assert.Equal(OperatorEffects.ControlFlow, step.Contract.Effects);
        Assert.Equal(kind, Assert.IsType<ControlFlow>(step.Operation).Kind);
        Assert.Equal(kind, Assert.Single(binding.Program.DescribeProgram().Steps).Semantics!.Kind);
        Assert.True(RegionWork.Estimate(binding.Program) > 0);
        Assert.Null(RegionBinding.TryBind(graph, binding.Program.TensorBytes - 1, default));
        var rebound = RegionModel.Build(binding.Program, default);
        var root = Assert.Single(rebound.Graph.Node, n => n.OpType == kind.ToString());
        Assert.Equal(kind == OperationKind.If ? 2 : 1, root.Attribute.Count(a => a.G != null));
        return binding;
    }

    private static byte[][] Data(OperationKind kind, bool second) => kind switch
    {
        OperationKind.If => [[second ? (byte)0 : (byte)1], Bytes(Seed), Bytes(Shift)],
        OperationKind.Loop when second => [[0], Bytes(Seed), Bytes(Shift)],
        OperationKind.Loop => [Bytes(Seed), Bytes(Shift)],
        _ => [Bytes(Seed), Bytes(Sequence)]
    };

    private static byte[] Reference(OperationKind kind, bool second)
    {
        var state = (float[])Seed.Clone();
        for (int j = 0; j < state.Length; ++j)
        {
            if (kind == OperationKind.If) state[j] = second ? Shift[j] + Shift[j] : Seed[j] - Shift[j];
            else if (kind == OperationKind.Loop)
            {
                if (!second)
                    for (int i = 0; i < 3; ++i) state[j] += Shift[j];
            }
            else for (int i = 0; i < 2; ++i)
                state[j] = Sequence[(second ? 1 - i : i) * 3 + j] - state[j];
        }
        return Bytes(state);
    }

    private static byte[] Bytes(float[] items) => MemoryMarshal.AsBytes(items.AsSpan()).ToArray();

    private static ModelProto Source(OperationKind kind, int opset, bool second)
    {
        var model = new ModelProto
        {
            IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = opset } },
            Graph = new GraphProto { Name = "control" }
        };
        bool batch = kind == OperationKind.Scan && opset == 8;
        var graph = model.Graph;
        if (kind == OperationKind.If || kind == OperationKind.Loop && second) graph.Input.Add(Bool("cond"));
        graph.Input.Add(batch ? F("a", 1, 3) : F("a", 3));
        graph.Input.Add(kind == OperationKind.Scan ? batch ? F("b", 1, 2, 3) : F("b", 2, 3) : F("b", 3));
        graph.Output.Add(batch ? F("result", 1, 3) : F("result", 3));
        var node = new NodeProto { OpType = kind.ToString(), Output = { "result" } };
        graph.Node.Add(node);
        if (kind == OperationKind.If)
        {
            node.Input.Add("cond");
            node.Attribute.Add(Body("then_branch", new GraphProto
            {
                Node = { Op("Sub", "t0", "a", "b") }, Output = { F("t0", 3) }
            }));
            node.Attribute.Add(Body("else_branch", new GraphProto
            {
                Node = { Op("Add", "t1", "b", "b") }, Output = { F("t1", 3) }
            }));
        }
        else if (kind == OperationKind.Loop)
        {
            graph.Initializer.Add(new TensorProto { Name = "limit", DataType = 7, Int64Data = { 3 } });
            node.Input.Add("limit");
            node.Input.Add(second ? "cond" : "");
            node.Input.Add("a");
            node.Attribute.Add(Body("body", new GraphProto
            {
                Input = { new TensorLayout(7, []).AsBoundary("index"), Bool("active"), F("current", 3) },
                Node = { Op("Identity", "keep", "active"), Op("Add", "next", "current", "b") },
                Output = { Bool("keep"), F("next", 3) }
            }));
        }
        else
        {
            if (batch) node.Input.Add("");
            node.Input.Add("a");
            node.Input.Add("b");
            node.Attribute.Add(new AttributeProto { Name = "num_scan_inputs", Type = AttributeKind.Int, I = 1 });
            if (second) node.Attribute.Add(new AttributeProto
            {
                Name = batch ? "directions" : "scan_input_directions", Type = AttributeKind.Ints, Ints = { 1 }
            });
            node.Attribute.Add(Body("body", new GraphProto
            {
                Input = { F("current", 3), F("sample", 3) },
                Node = { Op("Sub", "next", "sample", "current") }, Output = { F("next", 3) }
            }));
        }
        return model;
    }

    private static ValueInfoProto Bool(string name) => new TensorLayout(9, []).AsBoundary(name);
    private static ValueInfoProto F(string name, params long[] dimensions)
    {
        var value = new TensorLayout(1, dimensions).AsBoundary(name);
        for (int i = 0; i < dimensions.Length; ++i)
            value.Type.TensorType.Shape.Dim[i].DimValue = dimensions[i];
        return value;
    }

    private static NodeProto Op(string kind, string result, params string[] operands) =>
        new() { OpType = kind, Input = { operands }, Output = { result } };

    private static AttributeProto Body(string name, GraphProto graph)
    {
        graph.Name = name;
        return new AttributeProto { Name = name, Type = AttributeKind.Graph, G = graph };
    }
}
