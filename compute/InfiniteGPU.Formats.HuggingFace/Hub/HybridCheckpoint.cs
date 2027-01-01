using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // The combined file takes precedence for each declared modality. A tokenizer-only
    // processor may coexist with a standalone image processor on the same revision.
    private async Task<PipelineNetwork> BindHybridProcessorsAsync(PipelineBundle bundle, HybridPipeline path,
        HubReadPolicy policy, CancellationToken ct)
    {
        var model = path.Model;
        async Task<JsonDocument?> Read(string name)
        {
            if (bundle.Files.FirstOrDefault(f => f.Name == name) is not { } part) return null;
            return JsonDocument.Parse(part.Content ??
                await ReadFileAsync(Address(bundle, part), policy.MaxMetadataBytes, ct));
        }

        using var main = await Read(HybridAudioFilter.Processor);
        if (main != null) model = model.WithProcessor(main.RootElement);
        bool hasImage = main?.RootElement.TryGetProperty("image_processor", out _) == true;
        bool hasVideo = main?.RootElement.TryGetProperty("video_processor", out _) == true;
        bool requireImage = !hasImage && (model.Vision != null || model.Folded != null);
        if (requireImage || main == null && model.Audio != null)
        {
            using var standalone = await Read(HybridAudioFilter.Standalone);
            if (standalone != null)
            {
                var processor = standalone.RootElement;
                if (main == null && model.Audio != null) model = model.WithProcessor(processor, standalone: true);
                if (requireImage && model.Folded is { } folded)
                    model = model with { Folded = folded.WithProcessor(processor) };
                if (requireImage && model.Vision is { } tower && (model.Audio == null ||
                    processor.TryGetProperty("image_processor_type", out _) || processor.TryGetProperty("patch_size", out _)))
                    model = model with { Vision = tower with { Image = HybridVisionSampling.Read(processor, tower) } };
            }
        }
        if (!hasVideo && model.Vision is { } visual)
        {
            using var video = await Read("video_preprocessor_config.json");
            if (video != null)
                model = model with { Vision = visual with { Video = HybridVisionSampling.Read(video.RootElement, visual) } };
        }
        if (model.Folded is { Sampling.TileSize: <= 0 }) throw new NotSupportedException(TensorProgram.Incomplete);
        return (path with { Model = model }).Network();
    }

    private async Task<PipelineBundle> BindMediaMarkersAsync(PipelineBundle bundle, List<PipelineFile> files,
        HubReadPolicy policy, CancellationToken ct)
    {
        var config = files.FirstOrDefault(f => f.Name == "tokenizer_config.json");
        using var document = config == null ? null : JsonDocument.Parse(
            config.Content ?? await ReadFileAsync(Address(bundle, config), policy.MaxMetadataBytes, ct));
        var template = files.FirstOrDefault(f => f.Name == "chat_template.jinja");
        using var reader = template == null ? null : new StreamReader(new MemoryStream(
            template.Content ?? await ReadFileAsync(Address(bundle, template), policy.MaxMetadataBytes, ct), writable: false));
        var markers = MediaMarkers.Read(document?.RootElement, reader);
        var decoder = bundle.Decoder;
        if (bundle.Network?.GridPrompt != null && markers.HasChatTemplate && decoder?.Config.Axes != null && document != null)
            decoder = decoder with { Config = decoder.Config.WithChatTerminator(document.RootElement) };
        return bundle with { Markers = markers, Decoder = decoder };
    }

    // An auxiliary codec is model data from the same immutable revision, never an executable or a new repository.
    private async Task<JsonElement?> ReadCodecAsync(PipelineBundle bundle, JsonElement config, PublicRepository manifest,
        List<PipelineFile> selected, HubReadPolicy policy, CancellationToken ct)
    {
        if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty("depth_config", out _) ||
            !config.TryGetProperty("num_codebooks", out _) ||
            manifest.Files.SingleOrDefault(f => f.Remote == "audio_tokenizer/config.json") is not { } description ||
            manifest.Files.SingleOrDefault(f => f.Remote == "audio_tokenizer/model.safetensors") is not { } codec)
            return null;
        if (description.Bytes > policy.MaxMetadataBytes) throw new InvalidDataException(TensorProgram.Incomplete);
        var bytes = await ReadFileAsync(Address(bundle, description), policy.MaxMetadataBytes, ct);
        selected.Add(codec with { Name = "codec.safetensors", TensorPrefix = "audio_tokenizer." });
        ValidateFiles(selected, policy);
        return JsonSerializer.Deserialize<JsonElement>(bytes);
    }
}

public sealed partial record PipelineBundle
{
    public MediaMarkers Markers { get; init; } = new(false);
    public HubRevision? CodebookDecoder { get; init; }

    internal HubRevision? BindCodebookDecoder(WeightSlice[] weights, CodebookSampling sampling)
    {
        if (Decoder?.Config.Hybrid is not { } tower ||
            Network?.Hybrid?.Model is not { Codes: { } codes, Codec: { } codec, SpeechStart: { } start } model)
            return null;
        var feedback = new HybridFeedbackGeometry(codes, model.Prefix, start,
            codec.Decoder.Positions / codec.FrameStack, model.Bos, model.ImageToken, model.VideoToken, model.AudioToken,
            Markers, sampling);
        feedback.Validate(tower);
        var text = tower with { Feedback = feedback };
        text = text with { Storage = HybridTextLayout.Inspect(text, weights) };
        var config = (Decoder.Config with { Hybrid = text }).BindWeights(weights);
        return Decoder with { Config = config };
    }

    // A cached catalogue entry keeps the compact block costs for each input/output pair.
    // The full tensor directory remains local to the currently inspected revision.
    private Dictionary<(string Task, bool Feedback), PipelineLayout>? Paths { get; init; }

    internal PipelineBundle MeasurePaths(WeightSlice[] tensors, long metadata)
    {
        if (Network?.SequenceTables is { } tables && Network.SequenceClassifier == null &&
            Program is { } sequence && Layout != null)
        {
            var outputs = new Dictionary<(string Task, bool Feedback), PipelineLayout>();
            if (sequence.Supports("text2text-generation")) outputs.Add(("text2text-generation", false), Layout);
            PipelineLayout? encoder = null;
            foreach (string task in sequence.Tasks)
            {
                if (task is not ("feature-extraction" or "sentence-similarity")) continue;
                encoder ??= MeasureBranch(Network with { SequenceTables = tables with { EncoderOnly = true } }, tensors);
                outputs.Add((task, false), encoder);
            }
            return this with { Paths = outputs };
        }
        if (Network?.PatchVideo is { Classes: > 0 } video && Layout != null)
            return VisualPaths(Network with { PatchVideo = video.Features() }, "video-feature-extraction", "video-classification");
        if (Network?.Pyramid != null && Layout != null && Program != null)
        {
            var outputs = new Dictionary<(string Task, bool Feedback), PipelineLayout>();
            foreach (var task in Program.Tasks)
            {
                var route = Network.ForPyramidTask(task);
                outputs.Add((task, false), route == Network ? Layout : MeasureBranch(route, tensors));
            }
            return this with { Paths = outputs };
        }
        if (Layout != null && Supports("image-feature-extraction") && Network?.ImageFeatures() is { } features)
            return VisualPaths(features, "image-feature-extraction",
                Network.Mobile?.Mask != null ? "image-segmentation" : "image-classification");
        if (Network?.Contrastive is { } visual && Layout != null)
            return VisualPaths(Network.VisualFeatures(), visual.FeatureTask, visual.LabelTask);
        if (Network is { Family: PipelineFamily.Diffusion } && Program != null)
        {
            var outputs = new Dictionary<(string Task, bool Feedback), PipelineLayout>();
            foreach (var task in Program.Tasks)
            {
                // Image-conditioned routes, including optional conditioning, retain the full VAE.
                if (task is not ("text-to-image" or "text-to-video"))
                {
                    if (Layout != null) outputs.Add((task, false), Layout);
                    continue;
                }
                var network = Network with { TextConditionOnly = true };
                outputs.Add((task, false), network.Measure(tensors, metadata));
            }
            return this with { Paths = outputs };
        }
        if (Network is { HasSpeechOutputs: true } && Program != null)
        {
            var outputs = new Dictionary<(string Task, bool Feedback), PipelineLayout>();
            foreach (var task in Program.Tasks)
            {
                var network = Network.ForSpeechTask(task);
                var range = new LayerRange(0, network.Blocks);
                long bytes = Files.Where(f => !HubClient.IsCheckpointSource(f) &&
                    HubClient.StageMetadata(f.Name, network, range)).Sum(f => f.Bytes);
                outputs.Add((task, false), network.Measure(tensors, bytes));
            }
            return this with { Paths = outputs };
        }
        if (Network != null && (Network.Gated?.VisionConfig != null || Network.GridPrompt != null) &&
            Supports("text-generation") && Decoder is { Config: var config })
        {
            var text = Network.Gated != null ? Network.Gated.ForTask("text-generation").Network() :
                new PipelineNetwork(PipelineFamily.Causal, config.NumHiddenLayers, config.HiddenSize, config.IntermediateSize,
                    config.NumAttentionHeads, config.MaxPositionEmbeddings)
                    { LanguageRoot = new(config.Shape.LayerRoot, config.Shape.HeadName), Latent = config.Latent };
            text = text with { PackedRows = Network.PackedRows };
            var range = new LayerRange(0, text.Blocks);
            long bytes = Files.Where(f => !HubClient.IsCheckpointSource(f) &&
                HubClient.StageMetadata(f.Name, text, range)).Sum(f => f.Bytes);
            var projection = text.Measure(tensors, bytes, Decoder?.Config);
            return this with { Paths = new() { [("text-generation", false)] = projection } };
        }
        if (Network?.Hybrid is not { } path) return this;
        var layouts = new Dictionary<(string Task, bool Feedback), PipelineLayout>();
        foreach (var task in path.Model.Tasks())
        {
            foreach (int tokens in new[] { 1, 2 })
            {
                var route = path.Model.ForTask(task, tokens);
                var key = (task, route.Feedback);
                if (layouts.ContainsKey(key)) continue;
                var network = route.Network() with { PackedRows = Network.PackedRows };
                var layout = network.Measure(tensors, metadata, Decoder?.Config);
                if (layout.Blocks.Any(b => b.Transfer < 1)) throw new NotSupportedException(TensorProgram.Incomplete);
                layouts.Add(key, layout);
            }
        }
        return this with { Paths = layouts };

        PipelineBundle VisualPaths(PipelineNetwork features, string featureTask, string labelTask)
        {
            var outputs = new Dictionary<(string Task, bool Feedback), PipelineLayout>
                { [(featureTask, false)] = MeasureBranch(features, tensors) };
            if (Layout != null && Supports(labelTask)) outputs.Add((labelTask, false), Layout);
            return this with { Paths = outputs };
        }
    }

    private PipelineLayout MeasureBranch(PipelineNetwork network, WeightSlice[] tensors)
    {
        var range = new LayerRange(0, network.Blocks);
        long bytes = Files.Where(f => !HubClient.IsCheckpointSource(f) &&
            HubClient.StageMetadata(f.Name, network, range)).Sum(f => f.Bytes);
        return network.Measure(tensors, bytes);
    }

    public PipelineBundle ForTask(string task, int maxNewTokens)
    {
        if (Network?.SequenceTables != null && Network.SequenceClassifier == null)
        {
            if (Paths == null || !Paths.TryGetValue((task, false), out var selected))
                throw new InvalidDataException("Missing sequence route for the selected task.");
            return this with { Network = selected.Network, Layout = selected };
        }
        if (Network?.Contrastive != null || Paths != null &&
            (Network?.PatchVideo != null || Paths.ContainsKey(("image-feature-extraction", false))))
        {
            if (Paths == null || !Paths.TryGetValue((task, false), out var visual))
                throw new InvalidDataException("Missing visual encoder route for the selected task.");
            return this with { Network = visual.Network, Layout = visual };
        }
        if (Network is { Family: PipelineFamily.Diffusion } && Paths != null &&
            Paths.TryGetValue((task, false), out var prompt))
            return this with { Network = prompt.Network, Layout = prompt };
        if (task == "text-generation" && (Network?.Gated?.VisionConfig != null || Network?.GridPrompt != null))
        {
            if (Paths == null || !Paths.TryGetValue((task, false), out var text))
                throw new InvalidDataException("Missing text-only decoder layout.");
            return this with { Network = text.Network, Layout = text };
        }
        if (Network is { HasSpeechOutputs: true })
        {
            if (Paths == null || !Paths.TryGetValue((task, false), out var speech))
                throw new InvalidDataException("Missing speech output head.");
            return this with { Network = speech.Network, Layout = speech };
        }
        if (Network?.Hybrid is not { } path) return this;
        var route = path.Model.ForTask(task, maxNewTokens);
        if (Paths == null || !Paths.TryGetValue((task, route.Feedback), out var layout))
            throw new InvalidDataException("Missing model path.");
        return this with { Network = layout.Network, Layout = layout };
    }
}
