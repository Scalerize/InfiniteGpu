using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

internal static class WaveformChecks
{
    internal static async Task RunAsync(string directory, string wave, CancellationToken ct)
    {
        set_num_threads(1);
        var archive = new SafeTensorArchive(directory);
        string config = Path.Combine(directory, "config.json");
        var description = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(config));
        var network = TensorSchema.Bind(description, archive.Tensors).Network;
        if (network.Waveform is not { Buckets: > 0, Projection: > 0 } geometry)
            throw new InvalidDataException("Expected a gated waveform classifier.");
        VerifyAttention(archive, network, geometry);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Waveform-");
        try
        {
            string target = temp.CreateSubdirectory("copy").FullName;
            var settings = JsonNode.Parse(File.ReadAllBytes(config))!.AsObject();
            settings.Remove("architectures");
            settings["model_type"] = "different";
            string prefix = "changed.";
            var renamed = archive.Tensors.Select(t => t.Name.StartsWith(geometry.Prefix, StringComparison.Ordinal)
                ? t with { Name = prefix + t.Name[geometry.Prefix.Length..] } : t).ToArray();
            string linear = prefix + "encoder.layers.1.attention.gru_rel_pos_linear.weight";
            var copy = JsonSerializer.SerializeToElement(settings);
            SpeechEncoderChecks.Reject(() => TensorSchema.Bind(copy, renamed.Where(t => t.Name != linear).ToArray()));
            SpeechEncoderChecks.Reject(() => TensorSchema.Bind(copy, renamed.Where(t =>
                t.Name != prefix + WaveformGeometry.PositionTable + ".weight").ToArray()));
            File.Copy(Path.Combine(directory, "preprocessor_config.json"), Path.Combine(target, "preprocessor_config.json"));
            File.WriteAllBytes(Path.Combine(target, "config.json"), JsonSerializer.SerializeToUtf8Bytes(settings));
            LocalCheckpoint.Write(target, renamed);
            var baseline = await Run(directory);
            var replay = await Run(target);
            if (baseline.Json?.GetRawText() != replay.Json?.GetRawText())
                throw new InvalidDataException("Changing the waveform tensor prefix changed the prediction.");

            // Make the last normalized layer participate in a learned sum, even across a head-only cut.
            string weighted = temp.CreateSubdirectory("weighted").FullName;
            string file = Path.Combine(temp.FullName, "mix.bin");
            var values = Enumerable.Range(0, network.Layers + 1).Select(i => (i - 1) * 0.7f).ToArray();
            File.WriteAllBytes(file, MemoryMarshal.AsBytes(values.AsSpan()));
            settings["use_weighted_layer_sum"] = true;
            settings["do_stable_layer_norm"] = true;
            File.Copy(Path.Combine(directory, "preprocessor_config.json"), Path.Combine(weighted, "preprocessor_config.json"));
            File.WriteAllBytes(Path.Combine(weighted, "config.json"), JsonSerializer.SerializeToUtf8Bytes(settings));
            LocalCheckpoint.Write(weighted, [.. renamed, new("layer_weights", file, 0,
                values.Length * sizeof(float), "F32", [values.Length])]);
            await Run(weighted);
            await AcousticChecks.RunAsync([weighted, wave, "-", "4", "1", "1", "2", "audio-feature-extraction"], ct);
            Console.WriteLine("PASS renamed waveform, stable normalization, weighted states and shape validation");

            Task<PipelineReply> Run(string path) =>
                AcousticChecks.RunAsync([path, wave, "-", "4", "1", "1", "2", "audio-classification"], ct);
        }
        finally { temp.Delete(true); }
    }

    private static void VerifyAttention(SafeTensorArchive source, PipelineNetwork model, WaveformGeometry geometry)
    {
        const int frames = 181, tile = 17;
        int heads = model.Heads, width = model.Width, stride = width / heads;
        using var mode = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(source, default);
        string path = geometry.Prefix + "encoder.layers.1.attention.";
        var coefficients = Neural.Floats(weights[path + "gru_rel_pos_linear.weight"]);
        var bias = Neural.Floats(weights[path + "gru_rel_pos_linear.bias"]);
        var constant = Neural.Floats(weights[path + "gru_rel_pos_const"]);
        var table = Neural.Floats(weights[geometry.Prefix + WaveformGeometry.PositionTable + ".weight"]);
        var random = new Random(139);
        var samples = Enumerable.Range(0, frames * width).Select(_ => random.NextSingle() - .5f).ToArray();
        var input = tensor(samples).view(1, frames, width);
        var mask = new float[heads * frames * frames];
        int half = geometry.Buckets / 2, exact = half / 2;
        for (int h = 0; h < heads; h++)
        for (int i = 0; i < frames; i++)
        {
            double Gate(int group)
            {
                double acc = 0;
                for (int row = group * 4; row < group * 4 + 4; row++)
                {
                    acc += bias[row];
                    for (int j = 0; j < stride; j++)
                        acc += samples[i * width + h * stride + j] * coefficients[row * stride + j];
                }
                return 1 / (1 + Math.Exp(-acc));
            }
            double scale = 2 + Gate(0) * (Gate(1) * constant[h] - 1);
            for (int j = 0; j < frames; j++)
            {
                int distance = Math.Abs(j - i);
                int bucket = distance < exact ? distance : Math.Min(half - 1, exact + (int)((half - exact) *
                    Math.Log((double)distance / exact) / Math.Log((double)geometry.MaxDistance / exact)));
                if (j > i) bucket += half;
                mask[(h * frames + i) * frames + j] = (float)(scale * table[bucket * heads + h]);
            }
        }
        var expected = tensor(mask).view(1, heads, frames, frames);
        var dense = Neural.Attention(input, input, input, heads, expected);
        foreach (long threshold in new[] { 0L, 1L })
        {
            using var storage = new ModelWeights(source, default, streamFromBytes: threshold);
            var distances = GatedPositionBias.Distances(storage, geometry, frames);
            var attention = GatedPositionBias.ForLayer(storage, path, input, distances);
            double biasError = (attention(0, frames) - expected).abs().max().item<float>();
            var result = Neural.AttentionRows(input, input, input, heads, tile, default, attention);
            double error = (dense - result).abs().max().item<float>();
            if (!(biasError <= 1e-6 && error <= 1e-5)) throw new InvalidDataException("Invalid gated position bias.");
            Console.WriteLine($"PASS scalar gated position bias vs {tile}-row tiles, stream={threshold}, " +
                $"bias error {biasError:E2}, output error {error:E2}");
        }
    }
}
