using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.TestHost;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;
using AttributeType = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class OnnxRevisionTests(ITestOutputHelper log)
{
    [Fact]
    public void BoundSchemasAgreeWithTheOriginalOrtGraphAndIndependentReference()
    {
        int signatures = 0, elements = 0;
        var catalog = LibrarySchemas.Standard;
        var proof = new SignatureEvidence();
        var probes = ProbeKind.All().ToLookup(p => p.Operation);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        foreach (var schema in catalog.EnumerateSignatures())
        {
            if (OnnxOperations.Kind(schema) is not { } kind || schema.Since is not int revision ||
                EarlyOperatorTests.IsEarlier(schema)) continue;
            // Controls require the lexical scope and are checked against the original
            // ORT model and scalar reference for every schema by ControlFlowTests.
            if (ControlFlow.Supports(kind)) continue;
            proof.Verify(schema, () =>
            {
                if (kind == OperationKind.RandomSample)
                {
                    elements += SamplingTests.VerifyRevision(schema, proof, options);
                    return;
                }
                int opset = revision < 13 && ReferenceEquals(schema, catalog.Onnx(new("", schema.Name, 13)))
                    ? 13 : Math.Max(OnnxOperations.MinimumOpset, revision);
                string label = $"{schema.Name}@{revision} (opset {opset})";
                log.WriteLine(label);
                var (model, program, rebound, data, expected) = OnnxRevisionCase.Create(schema, kind, opset, probes);
                var output = program.Values[^1];
                Assert.True(output.Matches(rebound.Values[^1]), label);
                SpatialNormTests.SelectNativeFp32Version(model, kind);
                // The desktop test host uses ORT 1.24. Opset 26 runs on the extended ABI in isolation.
                // Here the scalar prefix reference also checks the portable split/multiply graph.
                var original = kind switch
                {
                    OperationKind.CumProd => expected,
                    // The pinned extended CPU runtime executes the raw opset 26 model
                    // in IsolationTests.RuntimeSwitch. The 1.24 host has no such kernel.
                    OperationKind.BitCast => BitCastTests.Reference(data),
                    OperationKind.TensorScatter => CacheUpdateTests.Reference(model, program, data, options),
                    OperationKind.DeformConv => DeformableTests.Reference(model, program, data, options, expected),
                    _ => RunFloatRevision(model, program, data, options)
                };
                var actual = Assert.Single(proof.For(schema).Execute(rebound, data, default, default).Tensors);
                if (kind is OperationKind.Acos or OperationKind.Asin or OperationKind.Atan or OperationKind.Cos or
                    OperationKind.Cosh or OperationKind.Exp or OperationKind.Log or OperationKind.Sigmoid or
                    OperationKind.Sin or OperationKind.Sinh or OperationKind.Tanh)
                    CompareTranscendental(label, kind, Assert.Single(data), original, actual);
                else if (kind is OperationKind.MeanVarianceNormalization or OperationKind.LpNormalization or
                    OperationKind.GlobalLpPool or OperationKind.GroupNormalization or OperationKind.RotaryEmbedding or
                    OperationKind.GridSample or OperationKind.GRU or OperationKind.LSTM or OperationKind.RNN or
                    OperationKind.DFT or OperationKind.STFT or OperationKind.DeformConv or OperationKind.Attention ||
                    SignalWindow.Supports(kind))
                    SpatialNormTests.Compare(label, original, actual);
                else Assert.Equal(original, actual);
                if (output.Type != ScalarType.Float32) Assert.Equal(expected, actual);
                else
                {
                    var values = MemoryMarshal.Cast<byte, float>(actual);
                    var reference = MemoryMarshal.Cast<byte, float>(expected);
                    for (int i = 0; i < values.Length; ++i)
                        Assert.True(MathF.Abs(values[i] - reference[i]) <= 5e-5f + 1e-4f * MathF.Abs(reference[i]), label);
                }
                elements += actual.Length / (output.Type switch
                {
                    ScalarType.Bool or ScalarType.UInt8 or ScalarType.Int8 => 1,
                    ScalarType.Int64 => sizeof(long),
                    _ => sizeof(float)
                });
            });
            signatures++;
        }
        proof.Complete(nameof(OnnxRevisionTests));
        Assert.Equal(497, signatures);
        log.WriteLine("Verified {0} ONNX revisions over {1} values.", proof.CasesRun, elements);
    }

    // Native libraries and vector math use different polynomial approximations. Both
    // must independently land near the correctly rounded FP32 value. Keep the bitwise
    // check for all exact operators and for signed zero.
    private void CompareTranscendental(string label, OperationKind kind, byte[] input, byte[] native, byte[] common)
    {
        var x = MemoryMarshal.Cast<byte, float>(input);
        var original = MemoryMarshal.Cast<byte, float>(native);
        var observed = MemoryMarshal.Cast<byte, float>(common);
        Assert.Equal(x.Length, original.Length);
        Assert.Equal(x.Length, observed.Length);
        long maxOriginal = 0, maxObserved = 0;
        for (int i = 0; i < x.Length; ++i)
        {
            double value = x[i];
            float expected = (float)(kind switch
            {
                OperationKind.Acos => Math.Acos(value),
                OperationKind.Asin => Math.Asin(value),
                OperationKind.Atan => Math.Atan(value),
                OperationKind.Cos => Math.Cos(value),
                OperationKind.Cosh => Math.Cosh(value),
                OperationKind.Exp => Math.Exp(value),
                OperationKind.Log => Math.Log(value),
                OperationKind.Sigmoid => 1d / (1 + Math.Exp(-value)),
                OperationKind.Sin => Math.Sin(value),
                OperationKind.Sinh => Math.Sinh(value),
                OperationKind.Tanh => Math.Tanh(value),
                _ => throw new InvalidDataException()
            });
            maxOriginal = Math.Max(maxOriginal, Error(expected, original[i]));
            maxObserved = Math.Max(maxObserved, Error(expected, observed[i]));
        }
        log.WriteLine("{0} maximum error in ULP, native {1}, common {2}", label, maxOriginal, maxObserved);
        Assert.InRange(maxOriginal, 0L, 8L);
        Assert.InRange(maxObserved, 0L, 8L);

        static long Error(float reference, float value)
        {
            Assert.True(float.IsFinite(reference) && float.IsFinite(value));
            Assert.Equal(float.IsNegative(reference), float.IsNegative(value));
            if (reference == 0f) Assert.Equal(0f, value);
            return Math.Abs((long)BitConverter.SingleToUInt32Bits(reference) - BitConverter.SingleToUInt32Bits(value));
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public void OneSidedInfinityFlagsMatchNativeOnnx(int opset)
    {
        float[] data = [float.PositiveInfinity, float.NegativeInfinity, float.NaN, 0, float.MaxValue];
        byte[][] inputs = [MemoryMarshal.AsBytes(data.AsSpan()).ToArray()];
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var executor = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (bool positive in new[] { false, true })
        {
            var source = new NodeProto
            {
                OpType = "IsInf", Input = { "t0" }, Output = { "t1" },
                Attribute =
                {
                    new AttributeProto { Name = "detect_negative", Type = AttributeType.Int, I = positive ? 0 : 1 },
                    new AttributeProto { Name = "detect_positive", Type = AttributeType.Int, I = positive ? 1 : 0 }
                }
            };
            var operation = Assert.IsType<SignedInfinity>(OnnxOperations.Normalize(source, opset, 1));
            Assert.Equal(positive, operation.Positive);
            var region = new Region([new(ScalarType.Float32, [5])], [new(operation, [0])], [1], 64);
            var raw = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
            raw.OpsetImport[0].Version = opset;
            raw.Graph.Node[0] = source;
            byte[] expected = positive ? [1, 0, 0, 0, 0] : [0, 1, 0, 0, 0];
            Assert.Equal(expected, RunOriginal(raw, region, inputs, options));
            Assert.Equal(expected, Assert.Single(executor.Execute(region, inputs, default, default).Tensors));
        }
    }

    [Theory]
    [InlineData("Sum", 6f, -3f)]
    [InlineData("Mean", 2f, -1f)]
    [InlineData("Min", 1f, -4f)]
    [InlineData("Max", 3f, 2f)]
    public void VariadicInputsFollowTheActiveBroadcastRules(string name, float first, float second)
    {
        var node = new NodeProto { OpType = name, Input = { "t0", "t1", "t2" }, Output = { "t3" } };
        float[][] samples = [[1, -4], [2, -1], [3, 2]];
        var data = samples.Select(v => MemoryMarshal.AsBytes(v.AsSpan()).ToArray()).ToArray();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var pair = new TensorSpec(ScalarType.Float32, [2]);
        var scalar = new TensorSpec(ScalarType.Float32, []);
        foreach (int opset in new[] { 7, 8, 18 })
        {
            var operation = Assert.IsType<TensorOperation>(OnnxOperations.Normalize(node, opset, 1));
            if (opset < 8) Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [pair, pair, scalar]));
            else Assert.True(pair.Matches(RegionShapes.Infer(operation, [pair, pair, scalar])));
            var graph = new Region([pair, pair, pair], [new(operation, [0, 1, 2])], [3], 32);
            var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(graph, default));
            original.OpsetImport[0].Version = opset;
            original.Graph.Node[0] = node;
            var actual = Assert.Single(cpu.Execute(graph, data, default, default).Tensors);
            Assert.Equal(RunOriginal(original, graph, data, options), actual);
            Assert.Equal(new[] { first, second }, MemoryMarshal.Cast<byte, float>(actual).ToArray());
        }
    }

    [Fact]
    public void LegacyClipValidatesBothAttributesAndBudgetsItsScalarBounds()
    {
        var node = new NodeProto { OpType = "Clip", Input = { "t0" }, Output = { "t1" } };
        var op = Assert.IsType<Clip>(OnnxOperations.Normalize(node, 10, 1));
        Assert.Equal((float.MinValue, float.MaxValue), op.Bounds!.Value);
        float[] values = [float.NegativeInfinity, -1, 2, float.PositiveInfinity];
        byte[][] data = [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()];
        Region Program(long limit) => new([new(ScalarType.Float32, [4])], [new(op, [0])], [1], limit);
        Assert.Throws<InvalidDataException>(() => Program(39));
        var graph = Program(40);
        Assert.Equal(40, graph.TensorBytes);
        var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(graph, default));
        original.Graph.Initializer.Clear();
        original.OpsetImport[0].Version = 10;
        original.Graph.Node[0] = node;
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var expected = RunOriginal(original, graph, data, options);
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(expected, Assert.Single(cpu.Execute(graph, data, default, default).Tensors));
        var bound = new AttributeProto { Name = "min", Type = AttributeType.Float, F = 1 };
        node.Attribute.Add(bound);
        Assert.Equal((1f, float.MaxValue), Assert.IsType<Clip>(OnnxOperations.Normalize(node, 10, 1)).Bounds!.Value);
        Assert.Null(OnnxOperations.Normalize(node, 11, 1));
        node.Attribute.Add(bound.Clone());
        Assert.Null(OnnxOperations.Normalize(node, 10, 1));
        node.Attribute[1].Name = "max";
        node.Attribute[1].F = 0;
        Assert.Null(OnnxOperations.Normalize(node, 10, 1));
        node.Attribute[1].F = float.NaN;
        Assert.Null(OnnxOperations.Normalize(node, 10, 1));
        node.Attribute[1].Type = AttributeType.Int;
        Assert.Null(OnnxOperations.Normalize(node, 10, 1));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(22)]
    public void OnlyTheSingleOutputEvaluationDropoutCanBecomeAnIdentity(int opset)
    {
        var contract = OperationCatalog.Standard.Onnx(OperatorKey.Onnx("", "Dropout", opset))!;
        Assert.Equal(OperatorEffects.Random, contract.Effects);
        Assert.Equal(PartitionRule.Whole, contract.Partition);
        var node = new NodeProto { OpType = "Dropout", Input = { "x" }, Output = { "y" } };
        var operation = Assert.IsType<InactiveDropout>(OnnxOperations.Normalize(node, opset, 2));
        Assert.Equal(.5, operation.Probability);
        var program = new Region([new(ScalarType.Float32, [2, 4])], [new(operation, [0])], [1], 64);
        var values = new float[] { 4, 0, -0f, float.NaN, 1, -7, float.PositiveInfinity, float.NegativeInfinity };
        byte[][] data = [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()];
        var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
        original.OpsetImport[0].Version = opset;
        var identity = Assert.Single(original.Graph.Node);
        Assert.Equal("Identity", identity.OpType);
        identity.OpType = "Dropout";
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        Assert.Equal(data[0], RunOriginal(original, program, data, options));
        using var cpu = OrtRegionBackend.Cpu(1).Compile(program, default);
        Assert.Equal(data[0], Assert.Single(cpu.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, program, data, data);

        node.Output.Add("mask");
        Assert.Null(OnnxOperations.Normalize(node, opset, 2));
        node.Output.RemoveAt(1);
        node.Input.Add("");
        node.Input.Add("training");
        Assert.Null(OnnxOperations.Normalize(node, opset, 2));
        node.Input.RemoveAt(2);
        node.Input[1] = "ratio";
        Assert.Null(OnnxOperations.Normalize(node, opset, 2));
        node.Input.RemoveAt(1);
        Assert.Null(OnnxOperations.Normalize(node, 6, 2));
        if (opset < 12)
        {
            node.Attribute.Add(new AttributeProto { Name = "ratio", Type = AttributeType.Float, F = .25f });
            Assert.Equal(.25, Assert.IsType<InactiveDropout>(OnnxOperations.Normalize(node, opset, 2)).Probability);
            node.Attribute[0].F = float.NaN;
            Assert.Null(OnnxOperations.Normalize(node, opset, 2));
            node.Attribute.Clear();
        }
        node.Attribute.Add(new AttributeProto { Name = "seed", Type = AttributeType.Int, I = 1 });
        Assert.Null(OnnxOperations.Normalize(node, opset, 2));
    }

    // Opset 22 added BF16. For these single-node FP32 cases the v21 contract is identical.
    // Always try the actual revision first. Never retry a shape, value or execution failure.
    internal static byte[] RunFloatRevision(ModelProto model, Region program, byte[][] data,
        SessionOptions options, int output = 0)
    {
        try { return RunOriginal(model, program, data, options, output); }
        catch (OnnxRuntimeException e) when (
            e.Message.StartsWith("[ErrorCode:NotImplemented] Could not find an implementation for ", StringComparison.Ordinal) &&
            model.OpsetImport is [{ Version: 22, Domain: "" or "ai.onnx" }] &&
            model.Graph.Node is [{ OpType: "MaxRoiPool" or "RoiAlign" or "Multinomial" or "RandomUniformLike" or
                "RandomNormalLike" or "RandomNormal" or "RandomUniform", Domain: "" or "ai.onnx" }] &&
            program.Values.All(static v => v.Type is ScalarType.Float32 or ScalarType.Int64 or ScalarType.Int32))
        {
            var equivalent = model.Clone();
            equivalent.OpsetImport[0].Version = 21;
            return RunOriginal(equivalent, program, data, options, output);
        }
    }

    internal static byte[] RunOriginal(ModelProto model, Region program, byte[][] data, SessionOptions options,
        int position = 0)
    {
        using var session = new InferenceSession(model.ToByteArray(), options);
        using var run = new RunOptions();
        var values = new OrtValue[data.Length];
        try
        {
            for (int i = 0; i < data.Length; ++i)
            {
                var spec = program.Values[i];
                var shape = spec.Dimensions.ToArray();
                values[i] = spec.Type switch
                {
                    ScalarType.Int32 => OrtValue.CreateTensorValueFromMemory(MemoryMarshal.Cast<byte, int>(data[i]).ToArray(), shape),
                    ScalarType.Int64 => OrtValue.CreateTensorValueFromMemory(MemoryMarshal.Cast<byte, long>(data[i]).ToArray(), shape),
                    ScalarType.Float32 => OrtValue.CreateTensorValueFromMemory(MemoryMarshal.Cast<byte, float>(data[i]).ToArray(), shape),
                    ScalarType.Bool => OrtValue.CreateTensorValueFromMemory(MemoryMarshal.Cast<byte, bool>(data[i]).ToArray(), shape),
                    ScalarType.UInt8 => OrtValue.CreateTensorValueFromMemory(data[i], shape),
                    ScalarType.Int8 => OrtValue.CreateTensorValueFromMemory(MemoryMarshal.Cast<byte, sbyte>(data[i]).ToArray(), shape),
                    _ => throw new InvalidDataException()
                };
            }
            using var outputs = session.Run(run, model.Graph.Input.Select(v => v.Name).ToArray(), values,
                [model.Graph.Output[position].Name]);
            var output = Assert.Single(outputs);
            var info = output.GetTensorTypeAndShape();
            var expected = program.Values[program.Outputs[position]];
            if (expected.VariableAxis == null) Assert.Equal(expected.Dimensions.ToArray(), info.Shape);
            else if (expected.CheckedBytes((ScalarType)info.ElementDataType, info.Shape) == 0) return [];
            Assert.Equal((int)expected.Type, (int)info.ElementDataType);
            return expected.Type switch
            {
                ScalarType.Bool => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<bool>()).ToArray(),
                ScalarType.UInt8 => output.GetTensorDataAsSpan<byte>().ToArray(),
                ScalarType.Int8 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<sbyte>()).ToArray(),
                ScalarType.Int32 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<int>()).ToArray(),
                ScalarType.Int64 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<long>()).ToArray(),
                _ => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<float>()).ToArray()
            };
        }
        finally
        {
            foreach (var value in values) value?.Dispose();
        }
    }

    [Theory]
    [InlineData("Softmax")]
    [InlineData("LogSoftmax")]
    public void RefuseImplicitFlatteningAcrossMoreThanOneAxis(string name)
    {
        var node = new NodeProto { OpType = name, Input = { "x" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(node, 11, 3));
        Assert.Null(OnnxOperations.Normalize(node, 12, 1));
        Assert.NotNull(OnnxOperations.Normalize(node, 12, 2));
        node.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeType.Int, I = 2 });
        Assert.NotNull(OnnxOperations.Normalize(node, 11, 3));
        Assert.Null(OnnxOperations.Normalize(node, 11, 4));
        Assert.NotNull(OnnxOperations.Normalize(node, 13, 4));
    }

    [Fact]
    public void EarlierBroadcastAndAttributeRulesAreNotUpgradedImplicitly()
    {
        var node = new NodeProto { OpType = "Sum", Input = { "x", "y" }, Output = { "z" } };
        var exact = Assert.IsType<TensorOperation>(OnnxOperations.Normalize(node, 7, 2));
        var general = Assert.IsType<TensorOperation>(OnnxOperations.Normalize(node, 8, 2));
        TensorSpec[] operands = [new(ScalarType.Float32, [2, 1]), new(ScalarType.Float32, [1, 3])];
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(exact, operands));
        Assert.Equal(new long[] { 2, 3 }, RegionShapes.Infer(general, operands).Dimensions.ToArray());
        node.OpType = "Clip";
        Assert.Null(OnnxOperations.Normalize(node, 10, 2));
        node.OpType = "Gemm";
        Assert.Null(OnnxOperations.Normalize(node, 10, 2));
        node.Input.Add("bias");
        Assert.NotNull(OnnxOperations.Normalize(node, 10, 2));
        node.OpType = "Concat";
        node.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeType.Int, I = -1 });
        Assert.Null(OnnxOperations.Normalize(node, 10, 2));
        Assert.NotNull(OnnxOperations.Normalize(node, 11, 2));
    }

    [Fact]
    public void AxisAttributesCannotBeConfusedWithLaterParameterInputs()
    {
        var node = new NodeProto { OpType = "Unsqueeze", Input = { "x" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(node, 12, 2));
        node.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeType.Ints, Ints = { -1 } });
        Assert.NotNull(OnnxOperations.Normalize(node, 12, 2));
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        node.OpType = "ReduceSum";
        Assert.NotNull(OnnxOperations.Normalize(node, 12, 2));
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        node.Attribute.Add(new AttributeProto { Name = "noop_with_empty_axes", Type = AttributeType.Int, I = 0 });
        Assert.Null(OnnxOperations.Normalize(node, 12, 2));
    }
}
