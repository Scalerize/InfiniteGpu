using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class HuggingFaceModels(ITestOutputHelper output)
{
    private sealed class ModelFactAttribute : FactAttribute
    {
        public ModelFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_FIXTURES")))
                Skip = "Run Test-HuggingFace.ps1 to download pinned public ONNX models and enable real-model tests.";
        }
    }

    private static byte[] Verified(string name, string hash)
    {
        var file = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_FIXTURES")!, name);
        var bytes = File.ReadAllBytes(file);
        Assert.Equal(hash, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    [ModelFact]
    public void BertWithoutIntermediateAnnotations()
    {
        var model = Verified("bert.onnx", "083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93");
        NamedOnnxValue[] inputs =
        [
            Input("input_ids", new long[] { 2, 34, 52, 17, 66, 3 }, 1, 6),
            Input("attention_mask", new long[] { 1, 1, 1, 1, 1, 1 }, 1, 6),
            Input("token_type_ids", new long[6], 1, 6)
        ];
        Assert.Empty(Parser.Deserialize(model).Graph.ValueInfo);
        var start = Stopwatch.GetTimestamp();
        var stages = Compiler.Compile(model, inputs, 1 << 20, 3);
        output.WriteLine($"BERT: {stages.Count} stages, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms planning, {stages.Sum(s => s.TransferBytes)} intermediate bytes.");
        Assert.Equal(3, stages.Count);
        Inference.Compare(model, stages, inputs, 1e-4f);
        LoadedMeasurements.Record(output, "Tiny BERT", model, stages, inputs);
#if TEST_DIRECTML
        int kernels = 0;
        Inference.Compare(model, stages, inputs, 3e-3f, (stage, feeds) =>
        {
            var result = DirectMlProfile.Run(stage.ModelBytes, feeds, out int gpu, out int cpu, out var placement);
            output.WriteLine($"BERT stage {stage.Index} ONNX Runtime events: {gpu} DML, {cpu} CPU. {placement}.");
            kernels += gpu;
            return result;
        });
        Assert.True(kernels > 0, "No BERT operations reached DirectML.");
#endif
    }

    [ModelFact]
    public async Task BertUnevenMicrobatchesPreserveAllRows()
    {
        var model = Verified("bert.onnx", "083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93");
        NamedOnnxValue[] inputs =
        [
            Input("input_ids", Enumerable.Range(1, 30).Select(i => (long)i).ToArray(), 5, 6),
            Input("attention_mask", Enumerable.Repeat(1L, 30).ToArray(), 5, 6),
            Input("token_type_ids", new long[30], 5, 6)
        ];
        var stages = Compiler.Compile(model, inputs, 1 << 20, 3, microBatchCount: 2);
        var expected = Inference.Run(model, inputs);
        int writtenRows = 0;
        for (int i = 0; i < 2; i++)
        {
            var sliced = InferenceTensors.Slice(inputs, i, 2).ToArray();
            var result = Inference.Compare(model, stages, sliced, 1e-4f);
            foreach (var (name, value) in expected)
            {
                var entire = value.AsTensor<float>();
                var part = result[name].AsTensor<float>();
                int start = writtenRows * (int)entire.Length / 5;
                for (int j = 0; j < part.Length; j++)
                    Assert.InRange(Math.Abs(entire.GetValue(start + j) - part.GetValue(j)), 0f, 1e-4f);
            }
            writtenRows += sliced[0].AsTensor<long>().Dimensions[0];
        }
        Assert.Equal(5, writtenRows);
        await LoadedMeasurements.BertThroughput(output, model);
    }

    [ModelFact]
    public void QuantizedMiniLmOnThreeStages()
    {
        var model = Verified("minilm.onnx", "afdb6f1a0e45b715d0bb9b11772f032c399babd23bfc31fed1c170afc848bdb1");
        // "Hello world!" and "Hello there." with the pinned WordPiece tokenizer, without padded rows.
        NamedOnnxValue[] inputs =
        [
            Input("input_ids", new long[] { 101, 7592, 2088, 999, 102, 101, 7592, 2045, 1012, 102 }, 2, 5),
            Input("attention_mask", Enumerable.Repeat(1L, 10).ToArray(), 2, 5),
            Input("token_type_ids", new long[10], 2, 5)
        ];
        var start = Stopwatch.GetTimestamp();
        var stages = Compiler.Compile(model, inputs, 32 << 20, 3);
        output.WriteLine($"Quantized MiniLM: {stages.Count} stages, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms planning, {stages.Sum(s => s.TransferBytes)} intermediate bytes.");
        Assert.All(stages, s => Assert.InRange(s.EstimatedMemoryBytes, 1, 32 << 20));
        var final = Inference.Compare(model, stages, inputs, 1e-4f);
        LoadedMeasurements.Record(output, "MiniLM int8", model, stages, inputs);
        Assert.Equal([2, 5, 384], final["last_hidden_state"].AsTensor<float>().Dimensions.ToArray());
        // DynamicQuantizeLinear estimates one range over the entire tensor.
        // Splitting the sample axis would change the quantization scales.
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model, inputs, 32 << 20, 3, microBatchCount: 2));
    }

    [ModelFact]
    public void TinyStoriesIndependentPrompts()
    {
        var model = Verified("tinystories.onnx", "593db3ed55fb5afe4bd6549c9c0cc210f34706451cfe4638c707875d570b4eb3");
        var inputs = new List<NamedOnnxValue>
        {
            Input("input_ids", new long[] { 7454, 2402, 257, 7454, 2402, 281, 7454, 2402, 262, 7454, 2402, 257 }, 4, 3),
            Input("attention_mask", Enumerable.Repeat(1L, 12).ToArray(), 4, 3),
            Input("position_ids", Enumerable.Range(0, 12).Select(i => (long)(i % 3)).ToArray(), 4, 3)
        };
        for (int i = 0; i < 8; ++i)
            foreach (var key in new[] { "key", "value" })
                inputs.Add(Input($"past_key_values.{i}.{key}", Array.Empty<float>(), 4, 16, 0, 4));
        var stages = Compiler.Compile(model, inputs, 64 << 20, 3, microBatchCount: 4);
        Assert.Equal(3, stages.Count);
        var original = Inference.Run(model, inputs);
        for (int batch = 0; batch < 4; ++batch)
        {
            var sliced = InferenceTensors.Slice(inputs, batch, 4).ToArray();
            var actual = Inference.Compare(model, stages, sliced, 1e-4f);
            foreach (var (name, value) in actual)
            {
                var part = value.AsTensor<float>();
                var reference = original[name].AsTensor<float>();
                for (int i = 0; i < part.Length; ++i)
                {
                    float computed = part.GetValue(i);
                    float expected = reference.GetValue(checked((int)(batch * part.Length + i)));
                    if (Math.Abs(computed - expected) <= 1e-4f * Math.Max(1f, Math.Abs(expected))) continue;
                    Assert.Fail($"Unexpected {name} row {batch}[{i}]: expected {expected}, computed {computed}.");
                }
            }
        }
    }

    [ModelFact]
    public void TinyStoriesNextWordWithKvCache()
    {
        var model = Verified("tinystories.onnx", "593db3ed55fb5afe4bd6549c9c0cc210f34706451cfe4638c707875d570b4eb3");
        // "Once upon a", encoded with the tokenizer pinned in Test-HuggingFace.ps1.
        var inputs = new List<NamedOnnxValue>
        {
            Input("input_ids", new long[] { 7454, 2402, 257 }, 1, 3),
            Input("attention_mask", new long[] { 1, 1, 1 }, 1, 3),
            Input("position_ids", new long[] { 0, 1, 2 }, 1, 3)
        };
        for (int i = 0; i < 8; ++i)
            foreach (var key in new[] { "key", "value" })
                inputs.Add(Input($"past_key_values.{i}.{key}", Array.Empty<float>(), 1, 16, 0, 4));
        var start = Stopwatch.GetTimestamp();
        const int budget = 40 << 20;
        var stages = Compiler.Compile(model, inputs, budget);
        output.WriteLine($"Stage peak estimates {string.Join(", ", stages.Select(s => s.EstimatedMemoryBytes))}");
        output.WriteLine($"TinyStories: {stages.Count} stages, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms planning, {stages.Sum(s => s.TransferBytes)} intermediate bytes.");
        Assert.Equal(3, stages.Count);
        Assert.All(stages, s => Assert.True(s.EstimatedMemoryBytes <= budget));
        Assert.True(model.Length * 2 > budget);
        Assert.True(stages.Sum(s => s.TransferBytes) < 1 << 20, "Do not ship the transposed embedding on every token.");
        LoadedMeasurements.Record(output, "TinyStories", model, stages, inputs);
        using var first = new StageProcess(stages[0].ModelBytes);
        using var second = new StageProcess(stages[1].ModelBytes);
        using var third = new StageProcess(stages[2].ModelBytes);
        StageProcess[] workers = [first, second, third];
        Assert.Equal(3, workers.Select(w => w.Pid).Distinct().Count());
        output.WriteLine($"Independent ONNX process IDs: {string.Join(", ", workers.Select(w => w.Pid))}");
        var prefill = Inference.Compare(model, stages, inputs.ToArray(), 1e-4f,
            (stage, feeds) => workers[stage.Index].Run(feeds));
        var logits = prefill["logits"].AsTensor<float>();
        int next = Enumerable.Range(0, 50257).MaxBy(id => logits[0, 2, id]);
        output.WriteLine($"Once upon a -> {next}");
        Assert.Equal(640, next); // " time"

        // Reuse the same stages with a different token count and a non-empty cache.
        inputs.Clear();
        inputs.Add(Input("input_ids", new long[] { next }, 1, 1));
        inputs.Add(Input("attention_mask", new long[] { 1, 1, 1, 1 }, 1, 4));
        inputs.Add(Input("position_ids", new long[] { 3 }, 1, 1));
        for (int i = 0; i < 8; ++i)
            foreach (var key in new[] { "key", "value" })
                inputs.Add(Input($"past_key_values.{i}.{key}", prefill[$"present.{i}.{key}"].AsTensor<float>().ToArray(), 1, 16, 3, 4));
        Inference.Compare(model, stages, inputs.ToArray(), 1e-4f, (stage, feeds) => workers[stage.Index].Run(feeds));
    }
}
