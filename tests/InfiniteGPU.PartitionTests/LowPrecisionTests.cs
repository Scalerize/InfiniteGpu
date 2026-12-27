using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class LowPrecisionTests
{
    private static ModelProto Graph(int version = 25)
    {
        var model = Model();
        model.IrVersion = version == 25 ? 13 : 10;
        model.OpsetImport[0].Version = version;
        return model;
    }

    private static AttributeProto Number(string name, long value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };

    [Fact]
    public void InternalStorageHasOneConsistentBoundForAllDensities()
    {
        foreach (int type in new[] { 17, 18, 19, 20, 21, 22, 24, 25, 26 })
        {
            Assert.False(KernelProfileDto.CanTransfer(type));
            int lanes = type is 25 or 26 ? 4 : type is 21 or 22 ? 2 : 1;
            foreach (int n in new[] { 0, 1, 2, 3, 4, 5, 65 })
            {
                int bytes = (n + lanes - 1) / lanes;
                var packed = Enumerable.Repeat(0xa5, bytes).ToArray();
                var t = new TensorProto { DataType = type, Dims = { n }, Int32Data = { packed } };
                Assert.Equal(bytes, DenseTensorData.Inline(t).ByteCount);
                var converted = new byte[bytes];
                DenseTensorData.CopyTyped(t, 0, converted, default);
                Assert.All(converted, b => Assert.Equal(0xa5, b));
                t.RawData = ByteString.CopyFrom(converted);
                if (bytes > 0) Assert.Throws<InvalidDataException>(() => DenseTensorData.Inline(t));
                t.Int32Data.Clear();
                Assert.Equal(bytes, DenseTensorData.Inline(t).ByteCount);
                t.RawData = ByteString.CopyFrom(new byte[bytes + 1]);
                Assert.Throws<InvalidDataException>(() => DenseTensorData.Inline(t));
            }
            var invalid = new TensorProto { DataType = type, Dims = { 1 }, Int32Data = { 256 } };
            Assert.Throws<InvalidDataException>(() => DenseTensorData.Inline(invalid));
        }
        Assert.Equal(long.MaxValue / 4 + 1, TensorLayout.Bytes(26, long.MaxValue));
    }

    [Theory]
    [InlineData(17, 19)]
    [InlineData(18, 19)]
    [InlineData(19, 19)]
    [InlineData(20, 19)]
    [InlineData(21, 21)]
    [InlineData(22, 21)]
    [InlineData(24, 24)]
    [InlineData(25, 25)]
    [InlineData(26, 25)]
    public void ALocalRoundTripCannotCreateANewWireType(int type, int since)
    {
        var model = Graph();
        model.Graph.Input.Add(Tensor("x", 1, 5));
        model.Graph.Node.Add(PortableKernels.Cast("", "x", "q", type));
        model.Graph.Node.Add(PortableKernels.Cast("", "q", "float", 1));
        model.Graph.Node.Add(Op("Abs", ["float"], "y"));
        model.Graph.Output.Add(Tensor("y", 1, 5));
        var parsed = Parser.GetInputOutputNames(model);
        using var encoded = new MemoryStream(model.ToByteArray());
        var profile = new OnnxSignatureReader(encoded, default).Read().KernelProfile;
        Assert.NotNull(profile);
        Assert.Equal(profile, parsed.KernelProfile);
        Assert.Equal(1 << 1, profile.Types);
        Assert.Equal(type == 24, profile.CpuOnly);
        Assert.True(KernelRuntimeDto.Current.Supports(profile));
        Assert.Equal(!profile.CpuOnly, profile.AllowsPlacement(true, false));
        var cast = new OperatorKey("", "Cast", 25);
        foreach (var slot in new[] { "T1", "T2" })
        {
            Assert.Equal(profile.CpuOnly, RuntimeKernels.Desktop.Providers(cast, slot, (ScalarType)type) == KernelProviders.None);
            Assert.True(RuntimeKernels.CpuExtension.Providers(cast, slot, (ScalarType)type).HasFlag(KernelProviders.Cpu));
        }
        var plan = new OnnxGraph(model, new Dictionary<string, TensorLayout>(), new(null), default);
        Assert.False(plan.CanCut[1]);
        Assert.True(plan.CanCut[2]);
        Assert.Equal(TensorLayout.Bytes(type, 5), plan["q"].Bytes);
        var original = model.Clone();
        original.OpsetImport[0].Version = since - 1;
        Assert.Throws<NotSupportedException>(() =>
            new OnnxGraph(original, new Dictionary<string, TensorLayout>(), new(null), default));
        var exposed = model.Clone();
        exposed.Graph.Output[0] = Tensor("q", type, 5);
        Assert.Throws<NotSupportedException>(() =>
            new OnnxGraph(exposed, new Dictionary<string, TensorLayout>(), new(null), default));
        model.Graph.Input[0] = Tensor("q", type, 5);
        model.Graph.Node.RemoveAt(0);
        Assert.Throws<NotSupportedException>(() =>
            new OnnxGraph(model, new Dictionary<string, TensorLayout>(), new(null), default));
    }

    private static OnnxGraph Plan(ModelProto model) =>
        new(model, new Dictionary<string, TensorLayout>(), new(null), default);

    [Theory]
    [InlineData(17, 0x38)]
    [InlineData(18, 0x40)]
    [InlineData(19, 0x3c)]
    [InlineData(20, 0x40)]
    [InlineData(21, 0x11)]
    [InlineData(22, 0x11)]
    [InlineData(25, 0x55)]
    [InlineData(26, 0x55)]
    public void ARealProductUsesPackedParametersAndExchangesOnlyDenseActivations(int storage, int ones)
    {
        const int cap = 1 << 20;
        var model = Graph(storage < 25 ? 21 : 25);
        var graph = model.Graph;
        graph.Input.Add(Tensor("input", 1, 2, 5));
        graph.Output.Add(Tensor("output", 1, 2, 3));
        graph.Initializer.Add(new TensorProto { Name = "scale", DataType = 1, Dims = { 3 }, FloatData = { 1f, 0.5f, 2f } });
        var data = Enumerable.Repeat((byte)ones, checked((int)TensorLayout.Bytes(storage, 15))).ToArray();
        if (storage >= 21) data[^1] &= storage < 25 ? (byte)0x0f : (byte)0x3f;
        var packed = new TensorProto { Name = "packed", DataType = storage, Dims = { 5, 3 } };
        graph.Initializer.Add(packed);
        var dq = Op("DequantizeLinear", ["packed", "scale"], "weight");
        dq.Attribute.Add(Number("axis", 1));
        graph.Node.Add(dq);
        graph.Node.Add(Op("MatMul", ["input", "weight"], "product"));
        graph.Node.Add(Op("Neg", ["product"], "output"));
        var feeds = new[] { Input("input", new float[] { 1, 2, 3, 4, 5, 0, 0, 3, -1, 0 }, 2, 5) };
        foreach (bool typed in new[] { false, true })
        {
            if (typed)
            {
                packed.RawData = ByteString.Empty;
                packed.Int32Data.Add(data.Select(b => (int)b));
            }
            else packed.RawData = ByteString.CopyFrom(data);
            var original = model.ToByteArray();
            var plan = Plan(model);
            Assert.Equal(data.Length, plan["packed"].Bytes);
            Assert.Equal(60, plan["weight"].Bytes);
            Assert.Equal(60, plan.Nodes.Single(n => n.Operator.Name == "DequantizeLinear").ExtraMemory);
            Assert.True(plan.Nodes[0].IsWeightPreparation);
            Assert.False(plan.CanCut[1]);
            Assert.True(plan.CanCut[2]);
            using var stream = new MemoryStream(original);
            var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
            Assert.Equal(GraphRequirements.Inspect(model), profile);
            Assert.Equal(1 << 1, profile!.Types);
            Assert.True((profile.Operators & KernelProfileDto.Quantized) != 0);
            var stages = Compiler.Compile(original, feeds, cap, 2);
            Assert.Equal(2, stages.Count);
            Assert.Equal(new[] { "product" }, stages[0].OutputNames);
            var views = stages.Select(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph).ToArray();
            Assert.All(views.SelectMany(v => v.Input.Concat(v.Output)), port => Assert.Equal(1, port.Type.TensorType.ElemType));
            var stored = Assert.Single(views.SelectMany(v => v.Initializer), t => t.Name == packed.Name);
            Assert.Equal(data.Length, DenseTensorData.Inline(stored).ByteCount);
            Assert.Equal(original, model.ToByteArray());
            var result = Inference.Compare(original, stages, feeds, tolerance: 0);
            Assert.Equal(new float[] { -15, -7.5f, -30, -2, -1, -4 }, result["output"].AsTensor<float>().ToArray());
        }
    }

    [Theory]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(25)]
    [InlineData(26)]
    public void PackageSlicesAreMeasuredInPackedBytesAndNeverReinterpreted(int type)
    {
        int bytes = checked((int)TensorLayout.Bytes(type, 11));
        var data = Enumerable.Range(0, bytes + 2).Select(i => (byte)i).ToArray();
        using var stream = new MemoryStream(data);
        var t = new TensorProto
        {
            Name = "weight", Dims = { 11 }, DataType = type, DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData =
            {
                new StringStringEntryProto { Key = "location", Value = "weights.dat" },
                new StringStringEntryProto { Key = "offset", Value = "1" },
                new StringStringEntryProto { Key = "length", Value = bytes.ToString() }
            }
        };
        var pack = new Dictionary<string, Stream> { ["weights.dat"] = stream };
        var weights = new OnnxWeights(pack);
        Assert.Equal(bytes, weights.Inspect(t).Layout.ByteCount);
        var inline = weights.Materialize(t, default);
        Assert.Equal(data[1..^1], inline.RawData.ToByteArray());
        Assert.Equal(type, inline.DataType);
        foreach (var size in new[] { bytes - 1, bytes + 1 })
        {
            t.ExternalData[2].Value = size.ToString();
            Assert.Throws<InvalidDataException>(() => new OnnxWeights(pack).Inspect(t));
        }
    }

    [Fact]
    public void TypeWitnessCannotBeInventedAndConversionAttributesArePreserved()
    {
        var model = Graph();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 5));
        graph.Initializer.Add(new TensorProto { Name = "witness", DataType = 24, Int32Data = { 127 } });
        var op = Op("CastLike", ["x", "witness"], "q");
        op.Attribute.Add(Number("saturate", 0));
        op.Attribute.Add(new AttributeProto { Name = "round_mode", Type = AttributeProto.Types.AttributeType.String,
            S = ByteString.CopyFromUtf8("nearest") });
        graph.Node.Add(op);
        graph.Node.Add(PortableKernels.Cast("", "q", "y", 1));
        graph.Output.Add(Tensor("y", 1, 5));
        var before = model.ToByteArray();
        var lower = PortableKernels.Lower(model, default);
        Assert.Same(lower, PortableKernels.Lower(lower, default));
        Assert.Equal(before, model.ToByteArray());
        var cast = lower.Graph.Node[0];
        Assert.Equal("Cast", cast.OpType);
        Assert.Equal(24, cast.Attribute.Single(a => a.Name == "to").I);
        Assert.Equal(op.Attribute.ToArray(), cast.Attribute.Where(a => a.Name != "to").ToArray());
        Assert.True(new ExecutionAdmission(before, 4096, 4096, default).RequiresExtendedCpu);

        op.Attribute[0].I = 2;
        Assert.Throws<InvalidDataException>(() => Plan(model));
        op.Attribute[0].I = 0;
        op.Attribute[1].S = ByteString.CopyFromUtf8("other");
        Assert.Throws<InvalidDataException>(() => Plan(model));
        op.Attribute[1].S = ByteString.CopyFromUtf8("up");
        op.Attribute[0].Type = AttributeProto.Types.AttributeType.String;
        Assert.Throws<InvalidDataException>(() => Plan(model));
        op.Attribute.Clear();
        op.Attribute.Add(Number("unknown", 1));
        Assert.Throws<InvalidDataException>(() => Plan(model));
        op.Attribute.Clear();
        graph.Initializer.Clear();
        graph.ValueInfo.Add(Tensor("witness", 24));
        Assert.Same(model, PortableKernels.Lower(model, default));
        Assert.Throws<InvalidOperationException>(() => Plan(model));
        graph.Input.Add(Tensor("witness", 1));
        Assert.Throws<InvalidDataException>(() => PortableKernels.Lower(model, default));
    }

    [Fact]
    public void CheckedScaleConversionRequiresExplicitPrecisionAndRemainsInsideOneStage()
    {
        var model = Graph();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 2, 5));
        graph.Initializer.Add(new TensorProto { Name = "s", DataType = 24, Int32Data = { 127 } });
        var quantize = Op("QuantizeLinear", ["x", "s"], "q");
        quantize.Attribute.Add(Number("output_dtype", 22));
        var decode = Op("DequantizeLinear", ["q", "s"], "y");
        graph.Node.Add(quantize);
        graph.Node.Add(decode);
        graph.Output.Add(Tensor("y", 1, 2, 5));
        Assert.Throws<NotSupportedException>(() => Plan(model));
        quantize.Attribute.Add(Number("precision", 1));
        var unspecified = graph.Output[0];
        graph.Output[0] = Tensor("y", 24, 2, 5);
        Assert.Throws<NotSupportedException>(() => Plan(model));
        graph.Output[0] = unspecified;
        decode.Attribute.Add(Number("output_dtype", 1));
        var plan = Plan(model);
        Assert.Equal(5, plan["q"].Bytes);
        Assert.Equal(2, plan.Nodes.Count(op => op.Operator.Name == "Cast"));
        Assert.All(plan.Nodes.Where(op => op.Operator.Name is "DequantizeLinear" or "QuantizeLinear"),
            op => Assert.Equal(1, op.Inputs[1].Layout.ElementType));
        Assert.Same(plan.Model, PortableKernels.Lower(plan.Model, default));
        quantize.Attribute.Add(Number("axis", 1));
        quantize.Attribute.Add(Number("block_size", 2));
        Assert.Throws<InvalidOperationException>(() => Plan(model));
    }

    [Fact]
    public void AxisZeroPointAndScaleBoundsAreCheckedForPackedBlocks()
    {
        var model = Graph();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 2, 5));
        var scale = new TensorProto { Name = "scale", DataType = 1, Dims = { 2, 3 },
            FloatData = { 1f, 1f, 1f, 1f, 1f, 1f } };
        var zero = new TensorProto { Name = "zero", DataType = 26, Dims = { 2, 3 }, Int32Data = { 0, 0 } };
        graph.Initializer.Add(scale);
        graph.Initializer.Add(zero);
        var quant = Op("QuantizeLinear", ["x", "scale", "zero"], "q");
        var dq = Op("DequantizeLinear", ["q", "scale", "zero"], "y");
        foreach (var node in new[] { quant, dq })
        {
            node.Attribute.Add(Number("axis", -1));
            node.Attribute.Add(Number("block_size", 2));
            graph.Node.Add(node);
        }
        graph.Output.Add(Tensor("y", 1, 2, 5));
        var plan = Plan(model);
        Assert.Equal(3, plan["q"].Bytes);
        Assert.False(plan.CanCut[1]);
        quant.Attribute.Add(Number("output_dtype", 25));
        Assert.Throws<InvalidOperationException>(() => Plan(model));
        quant.Attribute.RemoveAt(2);
        zero.DataType = 25;
        Assert.Equal(25, Plan(model)["q"].Layout.ElementType);
        zero.Dims[0] = 3;
        zero.Dims[1] = 2;
        Assert.Throws<InvalidOperationException>(() => Plan(model));
        zero.Dims[0] = 2;
        zero.Dims[1] = 3;
        dq.Attribute[1].I = 3;
        Assert.Throws<InvalidOperationException>(() => Plan(model));
        dq.Attribute[1].I = 2;
        dq.Attribute[0].I = -3;
        Assert.Throws<InvalidOperationException>(() => Plan(model));
    }

    [Fact]
    public void ConversionAndUnfusedHalfProjectionScratchRespectTheSameBudgetAtAdmission()
    {
        var model = Graph(21);
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 10, 1024));
        graph.Node.Add(PortableKernels.Cast("", "x", "q", 17));
        graph.Node.Add(PortableKernels.Cast("", "q", "float", 1));
        graph.Output.Add(Tensor("float", 1, 1024));
        var plan = Plan(model);
        Assert.Equal(4096, plan.Nodes[0].ExtraMemory);
        var inputs = new[] { Input("x", new Microsoft.ML.OnnxRuntime.Float16[1024], 1024) };
        byte[] source = model.ToByteArray();
        long peak = new ExecutionAdmission(source, 1 << 20, 1 << 20, default).Verify(inputs, default);
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(source, peak - 1, 1 << 20, default).Verify(inputs, default));
        Assert.Equal(peak, new ExecutionAdmission(source, peak, 1 << 20, default).Verify(inputs, default));

        var fused = Op("MatMulNBits", ["x", "packed", "scales", "", "", "bias"], "out");
        fused.Domain = "com.microsoft";
        fused.Attribute.Add([Number("K", 32), Number("N", 4), Number("block_size", 16), Number("bits", 2)]);
        var call = new ShapeCall(new(fused.Domain, fused.OpType, 1), fused,
            [new(10, [2, 3, 32]), new(2, [4, 2, 4]), new(10, [4, 2]), null, null, new(10, [4])]);
        Assert.Equal((32 * 4 + 2 * 3 * 32 + 2 * 3 * 4 + 4 * 2 + 4) * sizeof(float),
            OperatorShapes.Standard.Bind(call.Key).Estimate!(call).WorkspaceBytes);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(25)]
    [InlineData(26)]
    public void InputPartitionsKeepSubByteLanesLocalAndNeverRestartTheScaleAxis(int storage)
    {
        // INT2/UINT2 must be run only in the independently bound extended CPU host.
        CheckRows(storage, execute: storage < 25);
    }

    internal static void CheckRows(int storage, bool execute)
    {
        var model = Graph();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", 5));
        g.Output.Add(Tensor("y", 1, "batch", 5));
        var scale = new TensorProto
        {
            Name = "scale", DataType = 1, Dims = { 5 }, FloatData = { 1f, 0.5f, 2f, 4f, 1f }
        };
        g.Initializer.Add(scale);
        var q = Op("QuantizeLinear", ["x", "scale"], "q");
        var dq = Op("DequantizeLinear", ["q", "scale"], "float");
        q.Attribute.Add(Number("output_dtype", storage));
        foreach (var node in new[] { q, dq })
        {
            node.Attribute.Add(Number("axis", 1));
            g.Node.Add(node);
        }
        g.Node.Add(Op("Neg", ["float"], "y"));
        var data = Enumerable.Range(0, 25).Select(i => (i % 2) * scale.FloatData[i % 5]).ToArray();
        var feeds = new[] { Input("x", data, 5, 5) };
        var shapes = TensorLayout.ReadInputs(feeds);
        OnnxGraph Resolve() => new(model, shapes, new(null), default);
        var plan = Resolve();
        Assert.False(plan.CanCut[1]);
        Assert.True(plan.CanCut[2]);
        Assert.False(plan.Nodes[1].IsWeightPreparation);
        MicroBatches.Inspect(plan, shapes, true);
        byte[] source = model.ToByteArray();
        CheckProfile(model, storage is 25 or 26);
        var stages = Compiler.Compile(source, feeds, 1 << 20, 2, microBatchCount: 3);
        Assert.Equal(2, stages.Count);
        Assert.Equal(new[] { "float" }, stages[0].OutputNames);
        Assert.Equal(storage is 25 or 26,
            new ExecutionAdmission(stages[0].ModelBytes, 1 << 20, 1 << 20, default).RequiresExtendedCpu);
        Assert.False(new ExecutionAdmission(stages[1].ModelBytes, 1 << 20, 1 << 20, default).RequiresExtendedCpu);
        for (int batch = 0; execute && batch < 3; ++batch)
        {
            var slice = InferenceTensors.Slice(feeds, batch, 3).ToArray();
            var result = Inference.Compare(source, stages, slice, tolerance: 0);
            Assert.Equal(slice[0].AsTensor<float>().Select(f => -f), result["y"].AsTensor<float>());
        }
        q.Attribute[^1].I = dq.Attribute[^1].I = 0;
        Assert.Throws<NotSupportedException>(() => MicroBatches.Inspect(Resolve(), shapes, true));
        q.Attribute[^1].I = dq.Attribute[^1].I = 1;
        model.OpsetImport[0].Version = 26;
        Assert.Throws<NotSupportedException>(() => MicroBatches.Inspect(Resolve(), shapes, true));
        model.OpsetImport[0].Version = 25;
        q.Attribute.Add(Number("block_size", 5));
        dq.Attribute.Add(Number("block_size", 5));
        scale.Dims.Add(1);
        Assert.Throws<NotSupportedException>(() => MicroBatches.Inspect(Resolve(), shapes, true));
    }

    [Fact]
    public void TheQuantizersOwnOutputTypeChoosesItsRuntimeInAMixedPrecisionGraph()
    {
        var model = Graph();
        var g = model.Graph;
        g.Input.Add(Tensor("data", 1, 5));
        g.Output.Add(Tensor("result", 1, 5));
        var zero = new TensorProto { Name = "zero", DataType = 25, Int32Data = { 0 } };
        g.Initializer.Add(new TensorProto { Name = "scale", DataType = 1, FloatData = { 1 } });
        g.Initializer.Add(zero);
        g.Initializer.Add(new TensorProto { Name = "other", DataType = 26, Dims = { 5 }, Int32Data = { 0, 0 } });
        g.Node.Add(PortableKernels.Cast("", "other", "bias", 1));
        var q = Op("QuantizeLinear", ["data", "scale", "zero"], "q");
        g.Node.Add(q);
        g.Node.Add(Op("DequantizeLinear", ["q", "scale"], "activation"));
        g.Node.Add(Op("Add", ["activation", "bias"], "result"));
        CheckProfile(model, true);
        zero.DataType = 2;
        CheckProfile(model, false);
        q.Input[2] = "";
        CheckProfile(model, false);
        q.Input.RemoveAt(2);
        q.Attribute.Add(Number("output_dtype", 22));
        CheckProfile(model, false);
        q.Attribute[0].I = 26;
        CheckProfile(model, true);
    }

    private static void CheckProfile(ModelProto model, bool cpu)
    {
        var source = model.ToByteArray();
        using var stream = new MemoryStream(source);
        var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
        Assert.Equal(Parser.GetInputOutputNames(model).KernelProfile, profile);
        Assert.Equal(cpu, profile!.CpuOnly);
        Assert.Equal(cpu, new ExecutionAdmission(source, 1 << 20, 1 << 20, default).RequiresExtendedCpu);
    }
}
