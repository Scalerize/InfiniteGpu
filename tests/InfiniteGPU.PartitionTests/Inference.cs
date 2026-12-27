using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

internal static class Inference
{
    internal static Dictionary<string, NamedOnnxValue> Run(byte[] model, IReadOnlyCollection<NamedOnnxValue> inputs)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(model, options);
        using var pins = new PinnedInferenceInputs(inputs as IReadOnlyList<NamedOnnxValue> ?? inputs.ToArray());
        using var results = session.Run(pins.Names, pins.Values);
        return results.ToDictionary(r => r.Name, r => Copy(r.Name, r.Value));
    }

    private static NamedOnnxValue Copy(string name, object value) => value switch
    {
        Tensor<float> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<BFloat16> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<long> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<int> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<bool> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<byte> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<sbyte> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<short> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<ushort> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<uint> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<ulong> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<Float16> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<double> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        _ => throw new NotSupportedException($"Unrecognized output type in test harness: {value.GetType()}")
    };

    internal static Dictionary<string, NamedOnnxValue> Compare(
        byte[] source, IReadOnlyList<CompiledOnnxStage> stages, NamedOnnxValue[] inputs, float tolerance = 1e-5f,
        Func<CompiledOnnxStage, NamedOnnxValue[], Dictionary<string, NamedOnnxValue>>? worker = null)
    {
        new ExecutionAdmission(source, 1L << 30, 512 << 20, default).Verify(inputs, default);
        var whole = Run(source, inputs);
        var original = inputs.ToDictionary(x => x.Name);
        var results = new Dictionary<int, Dictionary<string, NamedOnnxValue>>();
        Assert.Single(stages, stage => stage.IsTerminal);
        Assert.True(stages[^1].IsTerminal);
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            Assert.Equal(i, stage.Index);
            Assert.All(stage.PredecessorIndices, p => Assert.InRange(p, 0, i - 1));
            var program = stages[stage.ProgramIndex ?? stage.Index];
            Assert.Same(program.ModelBytes, stage.ModelBytes);
            var feeds = stage.InputNames.Select((name, port) =>
            {
                var input = original.TryGetValue(name, out var value) ? value :
                    Assert.Single(stage.PredecessorIndices.Where(p => results[p].ContainsKey(name)).Select(p => results[p][name]));
                return program.InputNames[port] == name ? input : Copy(program.InputNames[port], input.Value);
            }).ToArray();
            Assert.All(stage.PredecessorIndices, p => Assert.Contains(stage.InputNames, results[p].ContainsKey));
            try
            {
                new ExecutionAdmission(stage.ModelBytes, stage.EstimatedMemoryBytes, 512 << 20, default).Verify(feeds, default);
            }
            catch (InsufficientMemoryException error)
            {
                var probe = new ExecutionAdmission(stage.ModelBytes, 1L << 30, 512 << 20, default);
                long measured = probe.Verify(feeds, default);
                string Ops(byte[] bytes) => string.Join("/", Onnx.ModelProto.Parser.ParseFrom(bytes).Graph.Node.Select(n => n.OpType));
                throw new InsufficientMemoryException($"Stage {i} requires {measured} bytes with {probe.Executable.Length} executable bytes ({Ops(probe.Executable)}). " +
                    $"The planner reserved {stage.EstimatedMemoryBytes} bytes for {stage.ModelBytes.Length} model bytes ({Ops(stage.ModelBytes)}).", error);
            }
            var current = worker is null
                ? Run(stage.ModelBytes, feeds).ToDictionary(p => p.Key, p => WireRoundTrip(p.Value))
                : worker(stage, feeds);
            Assert.Equal(stage.OutputNames.Order(), current.Keys.Order());
            results.Add(i, current);
        }
        var actual = results[stages.Count - 1];
        if (stages[^1].ProgramIndex.HasValue)
        {
            // The final lease returns only the original public outputs. The two
            // control scalars and any private state were checked on every run.
            Assert.True(actual.Count >= whole.Count + 2);
            actual = whole.Keys.ToDictionary(name => name, name => actual[name]);
        }
        Assert.Equal(whole.Keys.ToArray(), actual.Keys.ToArray());
        foreach (var (name, value) in whole)
        {
            var got = actual[name];
            if (value.Value is Tensor<float> t)
            {
                var computed = got.AsTensor<float>();
                Assert.NotNull(computed);
                Assert.True(t.Dimensions.SequenceEqual(computed.Dimensions));
                for (int i = 0; i < t.Length; i++)
                {
                    float a = t.GetValue(i), b = computed.GetValue(i);
                    // Matching signed infinities are legitimate mask values. With a
                    // non-finite relative scale even infinity versus a finite value
                    // would otherwise pass. NaNs must never compare equal.
                    if (a == b || float.IsFinite(a) && float.IsFinite(b) &&
                        Math.Abs(a - b) <= tolerance * Math.Max(1f, Math.Abs(a))) continue;
                    Assert.Fail($"Unexpected value {name}[{i}]: expected {a} versus actual {b}.");
                }
            }
            // The wire representation includes rank, shape and exact element type.
            else Assert.Equal(Packet(value), Packet(got));
        }
        return actual;
    }

    internal static NamedOnnxValue WireRoundTrip(NamedOnnxValue value) =>
        TensorCodec.Decode(value.Name, Packet(value));

    private static byte[] Packet(NamedOnnxValue value)
    {
        var copy = InferenceTensors.Copy(value, 64 << 20);
        return TensorCodec.Encode(copy.Data!, copy.Dimensions!, 64 << 20);
    }
}
