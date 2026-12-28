using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SampleProjectionTests
{
    [Fact]
    public void PureSamplesSurviveTypedTransportAndNeverReplayAnImplicitGenerator()
    {
        var cases = ProbeKind.All().Where(p => p.WordLaw != null).ToArray();
        Assert.Equal(28, cases.Length);
        foreach (var kind in cases)
        {
            var probe = new CalibrationProbe(kind, 11);
            var (input, expected) = probe.Data(3);
            var bytes = RegionModel.CompileCpu(probe.Program, default);
            var model = ModelProto.Parser.ParseFrom(bytes);
            var program = RegionModel.ReadCpu(model, bytes, probe.Program.TensorBytes, default);
            RegionPackage.Validate(program, input, default);
            Assert.False(program.HasRandomDraws);
            Assert.True(program.TensorBytes >= input.Sum(b => b.LongLength) + expected.Length);
            var actual = Assert.Single(RegionRuntime.ManagedOnly.Execute(program, input, default, default).Tensors);
            Assert.Equal(actual, Assert.Single(RegionRuntime.ManagedOnly.Execute(program, input, default, default).Tensors));
            if (kind.WordLaw != SampleLaw.Gaussian)
                Assert.Equal(expected, actual);
            else
            {
                var a = MemoryMarshal.Cast<byte, float>(expected);
                var b = MemoryMarshal.Cast<byte, float>(actual);
                for (int i = 0; i < a.Length; ++i) Assert.InRange(MathF.Abs(a[i] - b[i]), 0, 1e-5f);
            }
            model.Graph.Node[0].Attribute.Single().Ints[0] = 100;
            Assert.Throws<InvalidDataException>(() =>
                RegionModel.ReadCpu(model, model.ToByteArray(), program.TensorBytes, default));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(17)]
    [InlineData(16387)]
    public void UniformMatchesScalarProjectionAndBoundsEveryVectorLaneAndTail(int count)
    {
        var words = Enumerable.Range(0, count).Select(i => (i * 371321) & (SampleTransform.Resolution - 1)).ToArray();
        words[^1] = SampleTransform.Resolution - 1;
        var source = MemoryMarshal.AsBytes(words.AsSpan()).ToArray();
        var result = new byte[source.Length];
        var input = new TensorSpec(ScalarType.Int32, [count]);
        var output = new TensorSpec(ScalarType.Float32, [count]);
        var op = new SampleTransform(SampleLaw.Uniform, SampleInputs.Fixed, ScalarType.Float32, -1, 3);
        void Project() => ManagedArithmetic.Run(op, [input], [source], output, result, default);
        Project();
        for (int i = 0; i < count; ++i)
            Assert.Equal(words[i] / 4194304f - 1, MemoryMarshal.Cast<byte, float>(result)[i]);
        foreach (int i in new[] {0, count - 1})
        foreach (int bad in new[] {-1, SampleTransform.Resolution})
        {
            MemoryMarshal.Cast<byte, int>(source)[i] = bad;
            Assert.Throws<InvalidDataException>(Project);
            MemoryMarshal.Cast<byte, int>(source)[i] = 0;
        }
    }

    [Fact]
    public void ReservedWordsAreSeparateTypedInputsAndPrivateCopiesCannotBypassTheValueDomain()
    {
        FxStep draw = new(FxOp.Aten, -1,
            Call: new("randint", "", [], new(new AtenInteger("high", 8), new AtenIntegers("size", [3]))));
        FxStep copy = new(FxOp.Aten, 1, Call: new("clone", "", [1], new()));
        FxRegion source = new(0, 1, [draw, copy], [2]);
        var words = new FxTensor(FxElementType.Int32, [3], new byte[12]);
        var binding = FxBinding.ForExecution(source, [words], 1024, false, default);
        Assert.Equal(1, binding.Program.InputCount);
        Assert.Equal(12, binding.Program.Values[0].Bytes);
        var integers = new FxTensor(FxElementType.Int64, [3], new byte[24]);
        binding.ValidateOutputs([integers]);
        MemoryMarshal.Cast<byte, long>(integers.Data)[2] = 8;
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([integers]));
        var fake = new FxStep(FxOp.Aten, 0, Call: new("clone", "", [0], new()));
        Assert.Throws<InvalidDataException>(() => FxBinding.ForExecution(source with { Steps = [draw, fake] },
            [words], 1024, false, default));
        Assert.Throws<InvalidDataException>(() => FxBinding.ForExecution(source with { Outputs = [0] },
            [words], 1024, false, default));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(source, [words], 1024, true, default));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(source,
            [words with { Type = FxElementType.Float32 }], 1024, false, default));
    }

    [Fact]
    public void RejectsUnrepresentedDomainsAndBudgetsRandomInputsBeforeExecution()
    {
        var words = new TensorSpec(ScalarType.Int32, [16]);
        var shape = new TensorSpec(ScalarType.Float32, [16]);
        var op = new SampleTransform(SampleLaw.Gaussian, SampleInputs.Deviations, ScalarType.Float32, 0, 1);
        byte[] std = new byte[64];
        MemoryMarshal.Cast<byte, float>(std)[^1] = -1;
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(op, [shape, words], [std, new byte[64]],
            shape, new byte[64], default));
        Assert.Throws<InvalidDataException>(() => new Region([shape, words], [new(op, [0, 1])], [2], 191));
        Assert.Throws<InvalidDataException>(() => new SampleTransform(SampleLaw.Integer, SampleInputs.Fixed,
            ScalarType.Int64, 0, 3));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op,
            [new(ScalarType.Float32, [15]), new(ScalarType.Int32, [15])]));
        var signature = AtenOperations.Resolve("rand", "generator")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(signature, [words],
            new(new AtenIntegers("size", [16]), new AtenInteger("generator", 1))));
    }
}
