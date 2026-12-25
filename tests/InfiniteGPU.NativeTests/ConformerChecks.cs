using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

internal static partial class ConformerChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        await FeatureMatrixOutputChecks.RunAsync(ct);
        set_num_threads(1);
        using (var mode = inference_mode())
        {
            VerifyAttention(53, 7, 64, 8);
            VerifyAttention(101, 19, 7, 2);
            VerifyAttention(1, 1, 0, 0);
            VerifyStackedMel();
        }
        if (args.Length == 0) return;
        if (args is [var rawConformer])
        {
            VerifyConvolutional(rawConformer, ct);
            return;
        }
        if (args is not [var snapshot, var headers, var source, var wave, .. var export] || export.Length > 1)
            throw new ArgumentException("Expected a raw Conformer or [snapshot headers block-directory wave [export-directory]].");

        // Test an actual prefix of a large checkpoint from mixed-checks fetch-block.
        // Validate the full header first, then explicitly shorten the test graph to the received blocks.
        var slices = MixedPrecisionChecks.Headers(snapshot, headers);
        var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(snapshot, "config.json")))!.AsObject();
        var binding = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), slices);
        var network = binding.Network.ForSpeechTask("audio-feature-extraction");
        if (network.Waveform?.Conformer == null || network.Waveform.Terminal)
            throw new InvalidDataException("Expected an acoustic encoder with a final layer-local normalization.");
        var weights = new List<WeightSlice>();
        int blocks = 0;
        while (Directory.Exists(Path.Combine(source, $"block-{blocks}")))
        {
            var received = new SafeTensorArchive(Path.Combine(source, $"block-{blocks}"));
            var expected = slices.Where(t => network.Includes(t.Name, new(blocks, 1))).ToArray();
            if (expected.Length != received.Tensors.Count || expected.Any(t =>
                !received.Contains(t.Name) || received.Resolve(t.Name).Length != t.Length ||
                !received.Resolve(t.Name).Dimensions.AsSpan().SequenceEqual(t.Dimensions)))
                throw new InvalidDataException("The selected block differs from the original header.");
            weights.AddRange(received.Tensors);
            blocks++;
        }
        if (blocks < 2 || blocks > network.Blocks) throw new InvalidDataException("Missing encoder prefix.");
        Console.WriteLine($"PASS validated {network.Layers} layers against the header, running stem + {blocks - 1} layers, " +
            $"{weights.Sum(t => t.Length)} assigned bytes.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-AcousticPrefix-");
        try
        {
            string target = temp.CreateSubdirectory("subset").FullName;
            config["num_hidden_layers"] = blocks - 1;
            config.Remove("architectures");
            config["model_type"] = "different";
            File.WriteAllBytes(Path.Combine(target, "config.json"), JsonSerializer.SerializeToUtf8Bytes(config));
            File.Copy(Path.Combine(snapshot, "preprocessor_config.json"), Path.Combine(target, "preprocessor_config.json"));
            LocalCheckpoint.Write(target, weights.ToArray());
            await AcousticChecks.RunAsync([target, wave, "-", blocks.ToString(), "1", "1", "1",
                "audio-feature-extraction", .. export], ct);
        }
        finally { temp.Delete(true); }
    }

    private static void VerifyAttention(int frames, int tile, int left, int right)
    {
        using var scope = NewDisposeScope();
        const int heads = 3, width = 8;
        var random = new Random(932);
        float[] Values(int size) => Enumerable.Range(0, size).Select(_ => random.NextSingle() - .5f).ToArray();
        var samples = Values(heads * frames * width);
        var table = Values((left + right + 1) * width);
        var input = tensor(samples).view(1, heads, frames, width);
        var flattened = input.transpose(1, 2).reshape(1, frames, heads * width);
        var keys = ConformerAttention.RelativePositions(frames, heads * width)
            .view(1, -1, heads, width).permute(0, 2, 3, 1);
        var embeddings = tensor(table).view(-1, width);
        foreach (bool learned in new[] { false, true })
        {
            var expected = new float[heads * frames * frames];
            for (int h = 0; h < heads; h++)
            for (int i = 0; i < frames; i++)
            for (int j = 0; j < frames; j++)
            {
                double acc = 0;
                for (int d = 0; d < width; d++)
                {
                    int channel = h * width + d;
                    double angle = (i - j) * Math.Pow(10000, -2d * (channel / 2) / (heads * width));
                    var value = learned ? table[(Math.Clamp(j - i, -left, right) + left) * width + d] :
                        d % 2 == 0 ? Math.Sin(angle) : Math.Cos(angle);
                    acc += value * samples[(h * frames + i) * width + d];
                }
                expected[(h * frames + i) * frames + j] = (float)(acc / Math.Sqrt(width));
            }
            var bias = tensor(expected).view(1, heads, frames, frames);
            var baseline = Neural.Attention(flattened, flattened, flattened, heads, bias);
            var output = Neural.AttentionRows(flattened, flattened, flattened, heads, tile, default,
                (first, rows) => learned ? ConformerAttention.LearnedScores(input, embeddings, left, right, first, rows)
                    : ConformerAttention.ShiftedScores(input, keys, first, rows));
            float error = (output - baseline).abs().max().item<float>();
            if (!(error <= 1e-5f)) throw new InvalidDataException("Invalid relative attention.");
            Console.WriteLine($"PASS Conformer vs scalar, learned={learned} length={frames} tile={tile} error={error:E2}");
        }
    }

    private static void VerifyStackedMel()
    {
        using var scope = NewDisposeScope();
        var processor = new WaveformProcessor { NumMelBins = 16, FeatureSize = 16, Stride = 3 };
        var layout = new WaveformConformer(48, 31, true, "relative_key", 64, 8, 10000);
        var metadata = JsonSerializer.SerializeToElement(new { num_mel_bins = 16, stride = 3 });
        if (layout.Hop(metadata) != layout.Hop(processor.Bands, processor.Stride, processor.FeatureSize!.Value))
            throw new InvalidDataException("Worker and server disagree on the sampling step.");
        SpeechEncoderChecks.Reject(() => layout.Hop(JsonSerializer.SerializeToElement(new { num_mel_bins = 80, stride = 2 })));
        SpeechEncoderChecks.Reject(() => layout.Hop(JsonSerializer.SerializeToElement(new { num_mel_bins = 16,
            feature_size = 24, stride = 3 })));
        SpeechEncoderChecks.Reject(() => layout.Hop(1, int.MaxValue, 1));
        var stem = new StackedMelFeatures(processor);
        var random = new Random(217);
        var input = tensor(Enumerable.Range(0, WaveformConformer.Window + 11 * WaveformConformer.Step)
            .Select(_ => random.NextSingle() - .5f).ToArray());
        var actual = stem.Transform(input);
        if (!actual.shape.SequenceEqual([1L, 4L, 48L])) throw new InvalidDataException("Incorrect stacked feature count.");
        var ordered = actual.view(-1, processor.Bands);
        float mean = ordered.mean([0]).abs().max().item<float>();
        float varianceError = (ordered.square().sum([0]) / 11 - 1).abs().max().item<float>();
        if (mean > 1e-4 || varianceError > 1e-4 || !float.IsFinite(mean + varianceError))
            throw new InvalidDataException("Incorrect per-band normalization.");
        var shortInput = input.narrow(0, 0, WaveformConformer.Window + 2 * WaveformConformer.Step).zero_();
        if (stem.Transform(shortInput).abs().max().item<float>() != 0)
            throw new InvalidDataException("Silence produced non-zero normalized features.");
        Console.WriteLine($"PASS stacked filter bank, max mean={mean:E2} variance error={varianceError:E2}");
    }
}
