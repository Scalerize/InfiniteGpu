using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class ClassIndexLossTests(ITestOutputHelper log)
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 3]);
    private static readonly TensorSpec Labels = new(ScalarType.Int64, [2]);
    private static readonly TensorSpec Scalar = new(ScalarType.Float32, []);

    [Theory]
    [InlineData("NegativeLogLikelihoodLoss", 12)]
    [InlineData("NegativeLogLikelihoodLoss", 13)]
    [InlineData("NegativeLogLikelihoodLoss", 22)]
    [InlineData("SoftmaxCrossEntropyLoss", 12)]
    [InlineData("SoftmaxCrossEntropyLoss", 13)]
    public void OriginalGraphsMatchTheSharedOperationAcrossClassesAndPixels(string name, int opset)
    {
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        bool logits = name == "SoftmaxCrossEntropyLoss";
        float[] scores = [-1, -3, -2, -4, -6, -2, -1, -3, -2, -2, -5, -1,
                          -1, -8, -5, -2, -3, -1, -4, -6, -9, -5, -7, -2];
        long[] labels = [-100, 0, 1, 2, 0, 1, 2, -100];
        foreach (bool weighted in new[] { false, true })
        foreach (string reduction in new[] { "none", "mean", "sum" })
        {
            var node = Node(name, reduction, weighted, -100);
            var loss = Assert.IsType<ClassIndexLoss>(OnnxOperations.Normalize(node, opset, 4));
            Assert.Equal(weighted, loss.Weighted);
            Assert.Equal(logits, loss.Logits);
            TensorSpec[] shapes = [new(ScalarType.Float32, [2, 3, 2, 2]), new(ScalarType.Int64, [2, 2, 2])];
            float[] weights = weighted ? [.5f, 1, 2] : [1, 1, 1];
            byte[][] data = [Bytes(scores), Indices(labels)];
            if (weighted)
            {
                shapes = [.. shapes, new(ScalarType.Float32, [3])];
                data = [.. data, Bytes(weights)];
            }
            var reference = new double[labels.Length];
            double mass = 0;
            for (int i = 0; i < labels.Length; ++i)
            {
                int label = (int)labels[i];
                if (label == -100) continue;
                double Value(int c) => scores[i / 4 * 12 + c * 4 + i % 4];
                double partition = logits ? Math.Log(Enumerable.Range(0, 3).Sum(c => Math.Exp(Value(c)))) : 0;
                reference[i] = weights[label] * (partition - Value(label));
                mass += weights[label];
            }
            if (reduction != "none") reference = [reference.Sum() / (reduction == "mean" ? mass : 1)];
            var region = Program(loss, shapes);
            var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
            model.OpsetImport[0].Version = opset;
            UseOriginal(model, node);
            var native = OnnxRevisionTests.RunOriginal(model, region, data, options);
            var actual = Assert.Single(Cpu.Execute(region, data, default, default).Tensors);
            if (reduction == "none")
            {
                Assert.Equal(BitConverter.ToInt32(native), BitConverter.ToInt32(actual));
                Assert.Equal(BitConverter.ToInt32(native, native.Length - 4), BitConverter.ToInt32(actual, actual.Length - 4));
            }
            foreach (var output in new[] { actual, native })
            {
                var values = MemoryMarshal.Cast<byte, float>(output);
                Assert.Equal(reference.Length, values.Length);
                for (int i = 0; i < values.Length; ++i) Assert.InRange(Math.Abs(values[i] - reference[i]), 0, 1e-5);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnnxAndTorchPreserveTheOrderOfNegationAndMasking(bool onnx)
    {
        var loss = onnx
            ? Assert.IsType<ClassIndexLoss>(OnnxOperations.Normalize(Node("NegativeLogLikelihoodLoss", "none", false, -100), 13, 2))
            : Assert.IsType<ClassIndexLoss>(AtenOperations.Bind(AtenOperations.Resolve("nll_loss", "")!,
                [Matrix, Labels], new(new AtenInteger("reduction", 0))));
        var region = Program(loss, [Matrix, Labels]);
        var key = ProbeKind.Of(region, region.Steps[0]);
        Assert.Equal(onnx, key.ClassLoss.NegativeIgnoredZero);
        byte[][] data = [Bytes(-9, -3, -2, -4, -5, -6), Indices(-100, 2)];
        var expected = Bytes(BitConverter.Int32BitsToSingle(onnx ? int.MinValue : 0), 6);
        Assert.Equal(expected, Cpu.Execute(region, data, default, default).Tensors.Single());
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void IgnoredIndicesAreMaskedBeforeReductionEvenForNonFiniteScores()
    {
        var op = new ClassIndexLoss(OperationKind.NegativeLogLikelihoodLoss, LossReduction.Mean, 1, true);
        var region = Program(op, [Matrix, Labels, new(ScalarType.Float32, [3])]);
        byte[][] data = [Bytes(-9, float.NaN, -2, -4, -5, -6), Indices(1, 2), Bytes(1, 2, .5f)];
        Assert.Equal(Bytes(6), Cpu.Execute(region, data, default, default).Tensors.Single());
        data[1] = Indices(1, 1);
        Assert.True(float.IsNaN(BitConverter.ToSingle(Cpu.Execute(region, data, default, default).Tensors.Single())));
        data[1] = Indices(-1, 2);
        Assert.Throws<InvalidDataException>(() => Cpu.Execute(region, data, default, default));
        data[1] = Indices(2, 3);
        Assert.Throws<InvalidDataException>(() => Cpu.Execute(region, data, default, default));
    }

    [Fact]
    public void OnnxOmitsTheIgnoredClassByDefaultWhileTorchDefaultsToMinusOneHundred()
    {
        var node = Node("SoftmaxCrossEntropyLoss", "mean", false, -100);
        node.Attribute.Clear();
        var op = Assert.IsType<ClassIndexLoss>(OnnxOperations.Normalize(node, 13, 2));
        Assert.Null(op.IgnoreIndex);
        Assert.Equal(LossReduction.Mean, op.Reduction);
        var inputs = new[] { Matrix, Labels };
        byte[][] data = [Bytes(-1, -2, -3, -4, -5, -6), Indices(-100, 0)];
        Assert.Throws<InvalidDataException>(() => Cpu.Execute(Program(op, inputs), data, default, default));
        var aten = AtenOperations.Resolve("cross_entropy_loss", "")!;
        var torch = Assert.IsType<ClassIndexLoss>(AtenOperations.Bind(aten, inputs, new()));
        Assert.Equal(-100L, torch.IgnoreIndex);
        Assert.Equal(torch, OnnxOperations.Normalize(Node(node.OpType, "mean", false, -100), 13, 2));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(aten, inputs,
            new(new AtenNumber("label_smoothing", .1))));
        node.Output.Add("log_prob");
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        Assert.Null(OnnxOperations.Normalize(Node(node.OpType, "batchmean", false, -100), 13, 2));
        Assert.Throws<InvalidDataException>(() => Program(op, [Matrix, Matrix]));
        Assert.Throws<InvalidDataException>(() => Program(op, [Matrix, new(ScalarType.Int64, [1])]));
        var weighted = new ClassIndexLoss(op.Kind, op.Reduction, -100, true);
        Assert.Throws<InvalidDataException>(() => Program(weighted, [Matrix, Labels, new(ScalarType.Float32, [4])]));
        Assert.Throws<NotSupportedException>(() => new Region(inputs, [new(new TensorOperation(OperationKind.Identity),
            [1]), new(op, [0, 2])], [3], 4096));
    }

    [Theory]
    [InlineData(OperationKind.NegativeLogLikelihoodLoss, false)]
    [InlineData(OperationKind.NegativeLogLikelihoodLoss, true)]
    [InlineData(OperationKind.SoftmaxCrossEntropyLoss, false)]
    [InlineData(OperationKind.NegativeLogLikelihoodGradient, false)]
    public void EachProjectionReservesWorkspaceAndUsesOnlyAQualifiedDevice(OperationKind kind, bool weight)
    {
        var loss = new ClassIndexLoss(kind, LossReduction.Mean, -100, weighted: true, returnWeight: weight);
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 2]), Labels, new(ScalarType.Float32, [2])];
        byte[][] data = [Bytes(-1, -1, -3, -3), Indices(1, -100), Bytes(.5f, 2)];
        if (loss.Gradient)
        {
            inputs = [Scalar, .. inputs, Scalar];
            data = [Bytes(2), .. data, Bytes(2)];
        }
        var region = Program(loss, inputs);
        var expected = loss.Gradient ? Bytes(0, -2, 0, 0) : Bytes(weight ? 2 : loss.Logits ? MathF.Log(2) : 1);
        var result = Cpu.Execute(region, data, default, default);
        Assert.Equal(expected, result.Tensors.Single());
        Assert.True(RegionWork.Estimate(region) > 0);
        var bytes = region.Values.Sum(v => (long)v.Bytes) + loss.Workspace(16, 16, 2);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Program(loss, inputs, bytes - 1));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    private static Region Program(ClassIndexLoss loss, TensorSpec[] specs, long bytes = 4096) =>
        new(specs, [new(loss, [.. Enumerable.Range(0, specs.Length)])], [specs.Length], bytes);

    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Indices(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    internal static NodeProto Node(string name, string reduction, bool weighted, long ignore) => new()
    {
        OpType = name, Input = { Enumerable.Range(0, weighted ? 3 : 2).Select(RegionModel.Name) },
        Output = { RegionModel.Name(weighted ? 3 : 2) },
        Attribute =
        {
            new AttributeProto { Name = "reduction", Type = Attr.String, S = ByteString.CopyFromUtf8(reduction) },
            new AttributeProto { Name = "ignore_index", Type = Attr.Int, I = ignore }
        }
    };

    internal static void UseOriginal(ModelProto model, NodeProto node)
    {
        model.Graph.Node.Clear();
        model.Graph.Initializer.Clear();
        model.Graph.Node.Add(node);
    }
}
