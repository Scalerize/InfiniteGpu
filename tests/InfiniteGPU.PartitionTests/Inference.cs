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
        Tensor<long> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<int> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<bool> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
        Tensor<byte> t => Input(name, t.ToArray(), t.Dimensions.ToArray()),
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
            var feeds = stage.InputNames.Select(name => original.TryGetValue(name, out var value)
                ? value : Assert.Single(stage.PredecessorIndices.Where(p => results[p].ContainsKey(name)).Select(p => results[p][name]))).ToArray();
            Assert.All(stage.PredecessorIndices, p => Assert.Contains(stage.InputNames, results[p].ContainsKey));
            new ExecutionAdmission(stage.ModelBytes, stage.EstimatedMemoryBytes, 512 << 20, default).Verify(feeds, default);
            var current = worker is null
                ? Run(stage.ModelBytes, feeds).ToDictionary(p => p.Key, p => WireRoundTrip(p.Value))
                : worker(stage, feeds);
            Assert.Equal(stage.OutputNames.Order(), current.Keys.Order());
            results.Add(i, current);
        }
        var actual = results[stages.Count - 1];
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
                    if (Math.Abs(a - b) <= tolerance * Math.Max(1f, Math.Abs(a))) continue;
                    Assert.Fail($"Unexpected value {name}[{i}]: expected {a} versus actual {b}.");
                }
            }
            else if (value.Value is Tensor<long> longs)
                Assert.Equal(longs.ToArray(), got.AsTensor<long>().ToArray());
            else if (value.Value is Tensor<int> ints)
                Assert.Equal(ints.ToArray(), got.AsTensor<int>().ToArray());
            else if (value.Value is Tensor<bool> flags)
                Assert.Equal(flags.ToArray(), got.AsTensor<bool>().ToArray());
            else if (value.Value is Tensor<byte> bytes)
                Assert.Equal(bytes.ToArray(), got.AsTensor<byte>().ToArray());
            else throw new NotSupportedException();
        }
        return actual;
    }

    private static NamedOnnxValue WireRoundTrip(NamedOnnxValue value)
    {
        var copy = InferenceTensors.Copy(value, 64 << 20);
        var packet = TensorCodec.Encode(copy.Data!, copy.Dimensions!, 64 << 20);
        return TensorCodec.Decode(copy.Name, packet);
    }
}
