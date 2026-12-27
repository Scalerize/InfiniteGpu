using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    private sealed class ForecastTheoryAttribute : TheoryAttribute
    {
        public ForecastTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INFINITEGPU_FORECAST_FIXTURES")))
                Skip = "Generate the synthetic cases with tools/model_bridge/tests/forecast_fixtures.py.";
        }
    }

    [ForecastTheory]
    [InlineData("original", "sequence", 56, 8, 5)]
    [InlineData("manual", "sequence", 32, 8, 5)]
    [InlineData("sequence", "sequence", 56, 8, 5)]
    [InlineData("tensor", "tensor", 16, 4, 3)]
    [InlineData("mixer", "tensor", 12, 3, 3)]
    public async Task ForecastHistoryAndBatchRespectTheDeclaredProgram(string sample, string layout, int context,
        int horizon, int cases)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_FORECAST_FIXTURES")!, "forecast-" + sample);
        var source = await File.ReadAllBytesAsync(Path.Combine(root, "out", "model.onnx"));
        var proof = await File.ReadAllBytesAsync(Path.Combine(root, "out", "manifest.json"));
        var settings = await File.ReadAllBytesAsync(Path.Combine(root, "request.json"));
        var manifest = CaptureManifest.Verify(proof, source);
        void Refuse(Action<JsonNode> mutation)
        {
            var data = JsonNode.Parse(proof)!;
            mutation(data);
            Assert.Throws<InvalidDataException>(() => CaptureManifest.Verify(JsonSerializer.SerializeToUtf8Bytes(data), source));
        }
        var graph = await ReferenceGraphAsync(root, source, proof, manifest, selected =>
        {
            selected.VerifyRequest(settings);
            selected.RequireExportGuards();
            Assert.Equal(new TimeSeriesEvidence(1, layout, context, horizon), selected.Capture!.TimeSeries);
            if (sample == "manual")
            {
                var request = JsonNode.Parse(settings)!.AsObject();
                Assert.True(request.Remove("source"));
                var call = LibraryCall.Parse(request.ToJsonString())!;
                call.Verify(selected);
                var encoded = JsonNode.Parse(LibrarySource.Request(new { kind = "transformers" }, call))!;
                foreach (string field in new[] { "inputs", "outputs", "inputTree", "constants", "dimensions" })
                    Assert.True(JsonNode.DeepEquals(request[field], encoded[field]), field);
            }
        });
        Refuse(node => node["capture"]!["timeSeries"]!["context"] = context + 1);
        Refuse(node => node["capture"]!["timeSeries"]!["horizon"] = horizon + 1);
        Refuse(node => node["capture"]!["timeSeries"]!["layout"] = "batch");
        if (sample is "original" or "manual")
        {
            Assert.True(manifest.Source.CheckpointConversion is { Physical: 34, Logical: 38 });
            Assert.Equal(2, manifest.Capture!.WeightConversions!.Length);
            Refuse(node => node["source"]!["checkpointConversion"]!["physical"] = 35);
            Refuse(node => node["source"]!["checkpointConversion"]!["upstream"] = "main");
            Refuse(node => node["capture"]!["timeSeries"] = null);
            Refuse(node =>
            {
                var chunk = node["capture"]!["weightConversions"]![0]!["targets"]!.AsArray();
                string first = chunk[0]!.GetValue<string>();
                chunk[0] = chunk[1]!.GetValue<string>();
                chunk[1] = first;
            });
        }
        else Assert.Null(manifest.Source.CheckpointConversion);

        const int budget = 1 << 28;
        var admission = new ExecutionAdmission(graph, budget, 1 << 24, default);
        var folders = Directory.GetDirectories(Path.Combine(root, "cases")).Order().Prepend(root).ToArray();
        Assert.Equal(cases, folders.Length);
        foreach (var folder in folders)
        {
            var input = NumpyTensor.DecodeOwned("past_values", await File.ReadAllBytesAsync(Path.Combine(folder, "past_values.npy")));
            NamedOnnxValue[] values = [input];
            admission.Verify(values, default);
            var stages = Compiler.Compile(graph, values, budget, 2);
            Assert.Equal(2, stages.Count);
            var actual = Inference.Compare(graph, stages, values);
            using var expected = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, "expected.json")));
            foreach (var port in manifest.Outputs)
            {
                var tensor = actual[port.Name].AsTensor<float>();
                var gold = expected.RootElement.GetProperty(port.Name);
                Assert.Equal(gold.GetProperty("shape").Deserialize<int[]>(), tensor.Dimensions.ToArray());
                var numbers = Flatten(gold.GetProperty("values")).ToArray();
                Assert.Equal(numbers.LongLength, tensor.Length);
                float max = 0;
                for (int i = 0; i < numbers.Length; ++i)
                {
                    float error = Math.Abs(numbers[i] - tensor.GetValue(i));
                    Assert.InRange(error, 0, 1e-5f + 2e-5f * Math.Abs(numbers[i]));
                    max = Math.Max(max, error);
                }
                log.WriteLine($"{sample}/{Path.GetFileName(folder)}/{port.Name} max abs {max:E4}");
            }
            int size = input.AsTensor<float>().Dimensions[0];
            if (size < 2) continue;
            if (layout == "sequence")
            {
                Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph, values, budget, 2, microBatchCount: 2));
                continue;
            }
            var sliced = Compiler.Compile(graph, values, budget, 2, microBatchCount: 2);
            var parts = Enumerable.Range(0, 2).Select(i =>
                Inference.Compare(graph, sliced, InferenceTensors.Slice(values, i, 2).ToArray())).ToArray();
            foreach (var (name, value) in actual)
            {
                var all = value.AsTensor<float>().ToArray();
                var combined = parts.SelectMany(part => part[name].AsTensor<float>()).ToArray();
                Assert.Equal(all.Length, combined.Length);
                for (int i = 0; i < all.Length; ++i)
                    Assert.InRange(Math.Abs(all[i] - combined[i]), 0, 1e-5f + 2e-5f * Math.Abs(all[i]));
            }
        }
        NamedOnnxValue[] illegal = [Input("past_values", new float[context], context)];
        Assert.Throws<ArgumentException>(() => admission.Verify(illegal, default));
    }
}
