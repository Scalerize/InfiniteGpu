using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PortableFloat4Tests
{
    private const int Budget = 1 << 20;
    private static readonly float NegativeZero = BitConverter.Int32BitsToSingle(int.MinValue);

    private static ModelProto Graph(params object[] shape)
    {
        var model = Model("e2m1");
        model.IrVersion = 11;
        model.OpsetImport[0].Version = 23;
        model.Graph.Input.Add(Tensor("x", 1, shape));
        model.Graph.Output.Add(Tensor("y", 1, shape));
        return model;
    }

    private static ModelProto RoundTrip(int count)
    {
        var model = Graph(count);
        model.Graph.Node.Add(PortableKernels.Cast("", "x", "q", 23));
        model.Graph.Node.Add(PortableKernels.Cast("", "q", "y", 1));
        return model;
    }

    private static OnnxGraph Plan(ModelProto model) =>
        new(model, new Dictionary<string, TensorLayout>(), new(null), default);

    private static float[] Execute(ModelProto model, NamedOnnxValue feed)
    {
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default);
        long peak = admission.Verify([feed], default);
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(source, peak - 1, Budget, default).Verify([feed], default));
        var result = Inference.Run(admission.Executable, [feed]);
        admission.VerifyOutputs([InferenceTensors.Copy(result["y"], Budget)]);
        Assert.Equal(source, model.ToByteArray());
        return result["y"].AsTensor<float>().ToArray();
    }

    [Fact]
    public void RoundingAndSignedZeroAreCorrectEvenAtTheEndOfAnOddByte()
    {
        float[] x = [0, NegativeZero, .25f, -.25f, .75f, 1.25f, 1.75f, 2.5f, 3.5f, 5, 5.01f, -7,
            float.PositiveInfinity, float.NegativeInfinity, float.NaN, -1.5f, -.5f];
        float[] expected = [0, NegativeZero, 0, NegativeZero, 1, 1, 2, 2, 4, 4, 6, -6, 6, -6, NegativeZero, -1.5f, -.5f];
        var model = RoundTrip(x.Length);
        model.Graph.ValueInfo.Add(Tensor("q", 23, x.Length));
        var plan = Plan(model);
        Assert.Equal(9, plan["q"].Bytes);
        Assert.Equal(21, plan["q"].Layout.ElementType);
        Assert.False(plan.CanCut[plan["q"].Producer + 1]);
        Assert.False(KernelProfileDto.CanTransfer(23));
        Assert.False(KernelProfileDto.CanTransfer(21));
        Assert.Same(plan.Model, PortableKernels.Lower(plan.Model, default));
        Assert.Equal(23, model.Graph.ValueInfo[0].Type.TensorType.ElemType);
        var actual = Execute(model, Input("x", x, x.Length));
        Assert.Equal(expected.Select(BitConverter.SingleToInt32Bits), actual.Select(BitConverter.SingleToInt32Bits));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryLaneSurvivesLoadingAndCompilationWithoutChangingTheCheckpoint(bool typed)
    {
        byte[] packed = [0x10, 0x32, 0x54, 0x76, 0x98, 0xba, 0xdc, 0xfe, 0x01];
        float[] expected = [0, .5f, 1, 1.5f, 2, 3, 4, 6, NegativeZero, -.5f, -1, -1.5f, -2, -3, -4, -6, .5f];
        var model = Graph(expected.Length);
        var g = model.Graph;
        var weight = new TensorProto { Name = "w", DataType = 23, Dims = { expected.Length } };
        if (typed) weight.Int32Data.Add(packed.Select(b => (int)b));
        else weight.RawData = ByteString.CopyFrom(packed);
        g.Initializer.Add(weight);
        g.Input.Add(Tensor("w", 23, expected.Length));
        g.Node.Add(PortableKernels.Cast("", "w", "decoded", 1));
        g.Node.Add(Op("Mul", ["x", "decoded"], "y"));
        var source = model.ToByteArray();
        var plan = Plan(model);
        Assert.Equal(9, plan["w"].Bytes);
        var alias = Assert.Single(plan.Model.Graph.Initializer, item => item.Name == "w");
        Assert.Equal(21, alias.DataType);
        Assert.Same(weight.RawData, alias.RawData);
        Assert.Equal(weight.Int32Data.ToArray(), alias.Int32Data.ToArray());
        Assert.Equal("x", Assert.Single(plan.Model.Graph.Input).Name);
        Assert.All(plan.Nodes[..^1], step => Assert.True(step.IsWeightPreparation));
        // A two-stage split used to send 68 bytes of expanded weight for 9
        // stored bytes. Only the multiplication consumes a live activation.
        Assert.Null(new StagePlanner(plan, new StageBudget(Budget), 2, default).TryPlan(source.Length));
        var input = Input("x", Enumerable.Repeat(1f, expected.Length).ToArray(), expected.Length);
        var actual = Execute(model, input);
        Assert.Equal(expected.Select(BitConverter.SingleToInt32Bits), actual.Select(BitConverter.SingleToInt32Bits));
        var stage = Assert.Single(Compiler.Compile(source, [input], Budget, 1));
        var staged = Inference.Run(stage.ModelBytes, [input])["y"].AsTensor<float>();
        Assert.Equal(expected.Select(BitConverter.SingleToInt32Bits), staged.Select(BitConverter.SingleToInt32Bits));
        Assert.Equal(source, model.ToByteArray());
        Assert.Equal(23, weight.DataType);
    }

    [Fact]
    public void ExplicitNonZeroCenterParticipatesInBothLinearMaps()
    {
        // ONNX-23 defines y = cast(x / scale + zero) and x' = (y - zero) * scale.
        // Here zero is +1, the encoding 0x2. A tie at 1.25 rounds to 1.
        var model = Graph(5);
        var g = model.Graph;
        g.Initializer.Add(new TensorProto { Name = "s", DataType = 1, FloatData = { 2 } });
        g.Initializer.Add(new TensorProto { Name = "z", DataType = 23, Int32Data = { 2 } });
        g.Node.Add(Op("QuantizeLinear", ["x", "s", "z"], "q"));
        g.Node.Add(Op("DequantizeLinear", ["q", "s", "z"], "y"));
        var actual = Execute(model, Input("x", new float[] { 0, .5f, 1, 2, -2 }, 5));
        Assert.Equal(new float[] { 0, 0, 1, 2, -2 }, actual);
    }

    private static ModelProto Blocked(int width)
    {
        var model = Graph(2, width);
        var g = model.Graph;
        g.Initializer.Add(new TensorProto
        {
            Name = "s", DataType = 1, Dims = { 2, 2 }, FloatData = { 1, 2, 4, 8 }
        });
        var encode = Op("QuantizeLinear", ["x", "s"], "q");
        var decode = Op("DequantizeLinear", ["q", "s"], "y");
        foreach (var node in new[] { encode, decode })
        {
            node.Attribute.Add(OnnxExpression.Integer("axis", -1));
            node.Attribute.Add(OnnxExpression.Integer("block_size", 3));
            g.Node.Add(node);
        }
        encode.Attribute.Add(OnnxExpression.Integer("output_dtype", 23));
        return model;
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void EachBlockUsesItsOwnScaleAndTheFinalOneStopsAtTheTrueWidth(int width)
    {
        var model = Blocked(width);
        var range = InfiniteGPU.Compute.Operators.OperatorSchemas.Standard.Resolve(new("", "Range", 11));
        Assert.False(range.CanPrepare);
        Assert.Equal(InfiniteGPU.Compute.Operators.OperatorEffects.None, range.Effects);
        float[] input = Enumerable.Repeat(64f, width * 2).ToArray();
        float[] expected = Enumerable.Range(0, width * 2)
            .Select(i => 6f * (1 << (i / width * 2 + i % width / 3))).ToArray();
        Assert.Equal(expected, Execute(model, Input("x", input, 2, width)));
        var graph = Plan(model);
        Assert.Equal(width, graph["q"].Bytes);
        Assert.False(graph.CanCut[graph["q"].Producer + 1]);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void TheOnlyLayerTransferIsTheActivationNotTheExpandedWeightOrItsScales(int width)
    {
        var model = Blocked(width);
        var g = model.Graph;
        g.Initializer.Add(new TensorProto
        {
            Name = "w", DataType = 23, Dims = { 2, width },
            Int32Data = { Enumerable.Repeat(0x22, width) } // Two encodings of +1 per byte.
        });
        g.Node[0] = Op("Abs", ["x"], "a");
        g.Node[1].Input[0] = "w";
        g.Node[1].Output[0] = "matrix";
        g.Node.Add(Op("Mul", ["a", "matrix"], "y"));
        var input = Input("x", Enumerable.Repeat(-1f, 2 * width).ToArray(), 2, width);
        var stages = Compiler.Compile(model.ToByteArray(), [input], Budget, 2);
        Assert.Equal(2, stages.Count);
        Assert.Equal("a", Assert.Single(stages[0].OutputNames));
        Assert.Equal("a", Assert.Single(stages[1].InputNames));
        Assert.Equal(2L * width * sizeof(float), stages[1].TransferBytes);
        var activation = Inference.Run(stages[0].ModelBytes, [input])["a"];
        var lowered = ModelProto.Parser.ParseFrom(stages[1].ModelBytes);
        var reparsed = new OnnxGraph(lowered, TensorLayout.ReadInputs([activation]), new(null), default);
        Assert.True(reparsed.Nodes[reparsed["matrix"].Producer].IsWeightPreparation);
        Assert.False(reparsed.CanCut[reparsed["matrix"].Producer + 1]);
        var actual = Inference.Run(stages[1].ModelBytes, [activation])["y"].AsTensor<float>();
        Assert.Equal(Enumerable.Range(0, width * 2)
            .Select(i => (float)(1 << (i / width * 2 + i % width / 3))), actual);

        g.Initializer.RemoveAt(0);
        g.Input.Add(Tensor("s", 1, 2, 2));
        var live = Plan(model);
        Assert.False(live.Nodes[live["matrix"].Producer].IsWeightPreparation);
    }

    [Fact]
    public void GeneratedConstantsStillFitTheInitializerEnvelope()
    {
        var model = RoundTrip(3);
        int generated = PortableKernels.Lower(model, default).Graph.Initializer.Count;
        // Isolate the collection limit in the rewrite pass. Reuse an inert
        // header for padding instead of constructing 65,000 distinct tensors.
        var header = new TensorProto { Name = "padding", DataType = 1, FloatData = { 0 } };
        model.Graph.Initializer.Add(Enumerable.Repeat(header, OnnxEnvelope.MaxNodes - generated));
        Assert.Equal(OnnxEnvelope.MaxNodes, PortableKernels.Lower(model, default).Graph.Initializer.Count);
        model.Graph.Initializer.Add(header);
        var error = Assert.Throws<NotSupportedException>(() => PortableKernels.Lower(model, default));
        Assert.Equal(OnnxEnvelope.Limits().Message, error.Message);
    }

    [Fact]
    public void PartialWeightHintsAreOptionalAndFixedOnesMustMatch()
    {
        var model = Graph(2, 3);
        var g = model.Graph;
        g.Initializer.Add(new TensorProto { Name = "w", DataType = 23, Dims = { 2, 3 }, Int32Data = { 0, 0, 0 } });
        g.Node.Add(PortableKernels.Cast("", "w", "decoded", 1));
        g.Node.Add(Op("Mul", ["x", "decoded"], "y"));
        var info = new ValueInfoProto { Name = "w" };
        g.ValueInfo.Add(info);
        Assert.Equal(3, Plan(model)["w"].Bytes);
        Assert.Null(info.Type);
        info.Type = Tensor("w", 23, "batch", 3).Type;
        Assert.Equal(3, Plan(model)["w"].Bytes);
        info.Type = Tensor("w", 23, "batch", 2).Type;
        Assert.Throws<ArgumentException>(() => Plan(model));
        info.Type = Tensor("w", 21, 2, 3).Type;
        Assert.Throws<InvalidDataException>(() => Plan(model));
    }

    [Fact]
    public void UnrelatedLookupsAndMutableConversionsKeepIndependentBoundaries()
    {
        var model = Graph(3);
        var g = model.Graph;
        g.Initializer.Add(new TensorProto { Name = "w", DataType = 23, Dims = { 3 }, Int32Data = { 0x22, 2 } });
        g.Initializer.Add(new TensorProto { Name = "table", DataType = 1, Dims = { 2 }, FloatData = { 1, 7 } });
        g.Initializer.Add(new TensorProto { Name = "rows", DataType = 6, Dims = { 3 }, Int32Data = { 1, 0, 1 } });
        g.Node.Add(Op("Gather", ["table", "rows"], "ordinary"));
        g.Node.Add(Op("Add", ["x", "ordinary"], "a"));
        g.Node.Add(PortableKernels.Cast("", "w", "decoded", 1));
        g.Node.Add(Op("Mul", ["a", "decoded"], "y"));
        var graph = Plan(model);
        Assert.False(graph.Nodes[graph["ordinary"].Producer].IsWeightPreparation);
        Assert.True(graph.Nodes[graph["decoded"].Producer].IsWeightPreparation);
        var mutable = new OnnxGraph(model, new Dictionary<string, TensorLayout>(), new(null), default,
            mutableOutputs: new HashSet<string> { "decoded" });
        Assert.False(mutable.Nodes[mutable["decoded"].Producer].IsWeightPreparation);
    }

    [Theory]
    [InlineData(23, false)]
    [InlineData(25, false)]
    [InlineData(26, true)]
    public void AdmissionKeepsTheOriginalSignatureAndLibraryPolicy(int version, bool cpu)
    {
        var model = RoundTrip(3);
        model.OpsetImport[0].Version = version;
        byte[] source = model.ToByteArray();
        using var stream = new MemoryStream(source);
        var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
        Assert.Equal(Parser.GetInputOutputNames(model).KernelProfile, profile);
        Assert.NotNull(profile);
        Assert.Equal(1 << 1, profile.Types);
        Assert.True((profile.Operators & KernelProfileDto.Quantized) != 0);
        Assert.Equal(cpu, profile.CpuOnly);
        Assert.Equal(!cpu, profile.AllowsPlacement(true, false));
        Assert.Equal(cpu, new ExecutionAdmission(source, Budget, Budget, default).RequiresExtendedCpu);
    }

    [Fact]
    public void InvalidGeometryAndUnprovenPrecisionCannotBeHiddenByABroadcast()
    {
        var model = Blocked(5);
        var g = model.Graph;
        var q = g.Node[0];
        q.Attribute[1].I = 2;
        Assert.Throws<InvalidOperationException>(() => Plan(model));
        q.Attribute[1].I = 3;
        q.Attribute[0].I = -3;
        Assert.Throws<InvalidOperationException>(() => Plan(model));
        q.Attribute[0].I = -1;
        q.Attribute.Add(OnnxExpression.Integer("precision", 10));
        Assert.Throws<NotSupportedException>(() => Plan(model));
        q.Attribute.RemoveAt(3);
        q.Input.Add("z");
        var zero = new TensorProto { Name = "z", DataType = 23, Dims = { 4 }, Int32Data = { 0, 0 } };
        g.Initializer.Add(zero);
        Assert.Throws<InvalidOperationException>(() => Plan(model));
        zero.Dims[0] = 2;
        zero.Dims.Add(2);
        zero.Int32Data[1] = 256;
        Assert.Throws<InvalidDataException>(() => Plan(model));
        zero.Int32Data[1] = 0;
        zero.DataType = 21;
        Assert.Throws<InvalidOperationException>(() => Plan(model));
    }

    [Fact]
    public void ADisconnectedWitnessOrUnrepresentablePortCannotBecomeAnInternalInteger()
    {
        var model = RoundTrip(3);
        var g = model.Graph;
        model.OpsetImport[0].Version = 22;
        Assert.Throws<NotSupportedException>(() => Plan(model));
        model.OpsetImport[0].Version = 23;
        g.Output[0] = Tensor("q", 23, 3);
        Assert.Throws<NotSupportedException>(() => Plan(model));
        g.Output[0] = Tensor("y", 1, 3);
        g.Node.RemoveAt(0);
        g.Input[0] = Tensor("q", 23, 3);
        Assert.Throws<NotSupportedException>(() => Plan(model));
        g.Input[0] = Tensor("x", 1, 3);
        g.ValueInfo.Add(Tensor("absent", 23, 1));
        g.Node.Insert(0, Op("CastLike", ["x", "absent"], "q"));
        Assert.Throws<InvalidDataException>(() => Plan(model));
    }

    [Fact]
    public void EvenLexicalConsumersMustBeProvedBeforeRetyping()
    {
        var model = RoundTrip(3);
        var g = model.Graph;
        g.Input.Add(Tensor("choose", 9));
        var op = Op("If", ["choose"], "y");
        foreach (var name in new[] { "then_branch", "else_branch" })
            op.Attribute.Add(new AttributeProto
            {
                Name = name, Type = AttributeProto.Types.AttributeType.Graph,
                G = new GraphProto
                {
                    Name = name, Node = { PortableKernels.Cast("", "q", "r", 1) },
                    Output = { Tensor("r", 1, 3) }
                }
            });
        g.Node[1] = op;
        Assert.Throws<NotSupportedException>(() => PortableKernels.Lower(model, default));
        g.Node[1] = Op("Identity", ["q"], "other");
        g.Node.Add(PortableKernels.Cast("", "other", "y", 1));
        Assert.Throws<NotSupportedException>(() => PortableKernels.Lower(model, default));
        Assert.Throws<OperationCanceledException>(() => PortableKernels.Lower(model, new CancellationToken(true)));
    }
}
