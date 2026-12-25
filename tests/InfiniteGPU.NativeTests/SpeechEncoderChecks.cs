using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static class SpeechEncoderChecks
{
    internal static async Task RunAsync(string source, string wave, CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-AudioPooling-");
        try
        {
            string Local(string name) => temp.CreateSubdirectory(name).FullName;
            string original = Local("origin");
            var policy = new HubReadPolicy();
            using (var originalHub = new HubClient(new RepositoryFixture(source)))
            {
                var bundle = await originalHub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
                await originalHub.MaterializeAsync(bundle, new(0, bundle.Network!.Blocks), policy, original, ct);
            }
            string renamed = Local("copy");
            Prepare(renamed, original, temp.FullName);
            await AcousticChecks.RunAsync([renamed, wave, "-", "4", "1", "1", "2", "audio-classification"], ct);
            await AcousticChecks.RunAsync([renamed, wave, "-", "3", "1", "1", "2", "audio-feature-extraction"], ct);

            using var hub = new HubClient(new RepositoryFixture(renamed));
            var selected = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            var active = selected.ForTask("audio-classification", 1);
            var network = active.Network!;
            if (network.SpeechEncoder is not { Weighted: true, Classifier: true, Decoder: false, Prefix: "copy." } ||
                selected.Supports("automatic-speech-recognition"))
                throw new InvalidDataException("A renamed speech checkpoint lost its topology.");
            var features = selected.ForTask("audio-feature-extraction", 1).Network!;
            var classificationBudget = network.SpeechEncoder.Workspace(network, 0);
            var featureBudget = features.SpeechEncoder!.Workspace(features, 0);
            if (classificationBudget[^1] <= featureBudget[^1] || classificationBudget[1] <= featureBudget[1])
                throw new InvalidDataException("Unused weighted pooling or output head was charged to feature extraction.");
            var model = Local("model");
            await hub.MaterializeAsync(active, new(0, network.Blocks), policy, model, ct);
            var directory = Local("reference");
            File.Copy(wave, Path.Combine(directory, "input.audio"));
            var limits = new PipelineRuntimeLimits();
            var job = new PipelineJob(selected.Repository, selected.Revision, "audio-classification", 0, [], [], 1,
                PipelineBundle.Runtime, limits);
            var parameters = new PipelineParameters(job, []);
            var actual = PipelineRunner.RunModel(directory, model, parameters, limits, 1, ct);
            if (!actual.Ok || !actual.Json.HasValue) throw new InvalidDataException(actual.Error);
            var reference = Reference(directory, model, parameters, limits, ct);
            var labels = reference.Json!.Value.EnumerateArray().ToDictionary(row => row.GetProperty("label").GetString()!,
                row => row.GetProperty("score").GetDouble());
            double difference = actual.Json.Value.EnumerateArray().Max(row =>
                Math.Abs(row.GetProperty("score").GetDouble() - labels[row.GetProperty("label").GetString()!]));
            if (!(difference <= 1e-6)) throw new InvalidDataException("Weighted speech pooling differs from reference.");
            Console.WriteLine($"PASS renamed encoder and weighted hidden layers, max score difference {difference:G3}");
        }
        finally { temp.Delete(true); }
    }

    private static void Prepare(string target, string model, string root)
    {
        var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(model, "config.json")))!.AsObject();
        config.Remove("architectures");
        config["model_type"] = "renamed";
        config.Remove(SpeechEncoderGeometry.Property);
        config["use_weighted_layer_sum"] = true;
        var source = new SafeTensorArchive(model);
        int count = config["encoder_layers"]!.GetValue<int>() + 1;
        string coefficients = Path.Combine(root, "coefficients.bin");
        float[] values = Enumerable.Range(0, count).Select(i => (i - 1) * 0.72f).ToArray();
        File.WriteAllBytes(coefficients, MemoryMarshal.AsBytes(values.AsSpan()));
        var weights = source.Tensors.Select(t => t.Name.StartsWith("encoder.", StringComparison.Ordinal)
            ? t with { Name = "copy." + t.Name } : t).ToList();
        var description = JsonSerializer.SerializeToElement(config);
        Reject(() => TensorSchema.Bind(description, weights));
        weights.Add(new("layer_weights", coefficients, 0, count * sizeof(float), "F32", [count]));
        var shape = TensorSchema.Bind(description, weights);
        var geometry = shape.Network.SpeechEncoder!;
        Reject(() => geometry.WithProcessor(JsonSerializer.SerializeToElement(new { hop_length = int.MaxValue }),
            shape.Network.Positions));
        Reject(() => geometry.WithProcessor(JsonSerializer.SerializeToElement(new { feature_size = 1 }),
            shape.Network.Positions));
        Reject(() => geometry.WithProcessor(JsonSerializer.SerializeToElement(new { hop_length = "invalid" }),
            shape.Network.Positions));
        LocalCheckpoint.Write(target, weights.ToArray());
        File.WriteAllBytes(Path.Combine(target, "config.json"), JsonSerializer.SerializeToUtf8Bytes(config));
        File.Copy(Path.Combine(model, "preprocessor_config.json"), Path.Combine(target, "preprocessor_config.json"));
    }

    internal static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted inconsistent speech metadata.");
    }

    // Stack all layers explicitly here. Production retains only one running sum per independent window.
    private static PipelineReply Reference(string directory, string model, PipelineParameters parameters,
        PipelineRuntimeLimits limits, CancellationToken ct)
    {
        using var mode = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(new SafeTensorArchive(model), ct);
        var config = Configuration.Read<SequenceConfiguration>(model) with { Prefix = "copy." };
        var settings = Configuration.Read<AcousticSettings>(model, "preprocessor_config.json");
        var stage = new StageContext(directory, model, weights, parameters, limits, ct);
        var samples = WaveReference.Decode(File.ReadAllBytes(Path.Combine(directory, "input.audio")), settings.SamplingRate, limits, ct);
        var mix = weights["layer_weights"].softmax(0).view(-1, 1, 1, 1);
        var windows = new List<Tensor>();
        int frames = 2 * config.MaxSourcePositions;
        for (int first = 0; first < samples.Length; first += frames * settings.HopLength)
        {
            using var window = NewDisposeScope();
            var mel = MelFeatures.Whisper(samples, first, frames, config.NumMelBins, settings);
            Tensor Convolution(Tensor input, string name, int stride) =>
                nn.functional.conv1d(input, weights[name + ".weight"], weights[name + ".bias"],
                    stride: stride, padding: 1).gelu();
            var x = Convolution(Convolution(mel, "copy.encoder.conv1", 1), "copy.encoder.conv2", 2);
            var hidden = new List<Tensor> { x.transpose(1, 2) + weights["copy.encoder.embed_positions.weight"] };
            for (int i = 0; i < config.EncoderLayers; i++)
            {
                var slice = new PipelinePartition([new(i + 1, 1, 1, 1), new(i + 2, 1, 1, 1)]);
                var partial = stage with { Parameters = parameters with { Partition = slice } };
                hidden.Add(new SequenceTransformer(partial, config).Encode(hidden[^1]));
            }
            hidden[^1] = weights.Norm(hidden[^1], "copy.encoder.layer_norm", config.LayerNormEps);
            var combined = (stack(hidden.ToArray(), 0) * mix).sum([0]);
            windows.Add(weights.Linear(combined, "projector").mean([1]).MoveToOuterDisposeScope());
        }
        var pooled = cat(windows.ToArray(), 0).mean([0]);
        return AudioScores.Top(weights.Linear(pooled, "classifier"), config.Labels);
    }
}
