using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal interface IActivationLinkBudget
{
    int MaximumJsonBytes { get; }
}

/// <summary>A final language group owns an ordered batch. The visual or acoustic tower can
/// still run independent windows. The public input and output types stay those of the pipeline.</summary>
internal static class MediaPlanning
{
    internal static bool GeneratesFromVisualInput(string? pipeline) =>
        pipeline is "image-to-text" or "image-text-to-text" or "video-text-to-text";

    // A standalone pipeline response has no termination proof. Only a cooperative
    // language leader can authorize a call through its validated generation receipt.
    internal static MediaBudget ToolBudget(TemplateDefinition definition, BoundInputs inputs, MediaBudget? budget)
    {
        if (budget is not { Layout: { } layout, Sequences: 1, TextOnly: null, Model.Config.Axes: not null } ||
            inputs.Items is not [var row] || !row.TryGetValue("prompt", out var prompt) ||
            prompt.ValueKind != JsonValueKind.String ||
            (definition.Pipeline, layout.Kind) switch
            {
                ("image-text-to-text", MediaKind.Image) => !row.ContainsKey("image"),
                ("video-text-to-text", MediaKind.Video) => !row.ContainsKey("video"),
                _ => true
            })
            throw new AdmissionException(422, "This operation cannot verify tool call completion.");
        var rendered = layout with { ToolChat = true };
        try { _ = rendered.ToolSlot(prompt.GetString()!); }
        catch (InvalidDataException)
        {
            throw new AdmissionException(422, "This conversation cannot be combined with the selected media.");
        }
        return budget with { Layout = rendered };
    }

    // Perform the complete size check before quoting or looking for a worker. The two
    // planners must use the same measured grid, including on batches of different sizes.
    internal static (PipelineLimits Limits, MediaBudget? Decoder) Prepare(TemplateDefinition definition,
        PipelineBundle bundle, BoundInputs inputs, PipelineLimits policy)
    {
        try
        {
            var measured = ForRequest(definition, bundle, inputs, policy);
            return (measured, Budget(definition, inputs, bundle, measured));
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            throw new AdmissionException(422, "The media dimensions or prompt exceed this model's input or processing limits.");
        }
    }

    private static PipelineLimits MeasureGrid(PipelineNetwork? network, BoundInputs inputs, PipelineLimits policy,
        bool image = false)
    {
        if (network?.Hybrid is { Visual: true, Model.Folded: { } folded })
        {
            var bounds = default(HybridVisionBounds);
            foreach (var source in inputs.Resolutions)
            {
                var grid = folded.Sampling.Select(source.Height, source.Width, policy.MaxImagePixels, policy.MaxImageSide);
                bounds = bounds.Include(folded.Measure(grid));
            }
            return policy with
            {
                InputPixels = inputs.SourcePixels, InputGridRows = bounds.GroupRows,
                InputGridGroups = bounds.Groups, InputGridTotalRows = bounds.TotalRows
            };
        }
        int rows = 0;
        IVisionPatches? vision = network?.Hybrid is { Visual: true } hybrid ? hybrid.Model.Vision : network?.GridPrompt;
        if (vision != null)
        {
            bool video = network?.Hybrid?.Video ?? !image;
            var sampling = video ? vision.Video : vision.Image;
            foreach (var source in inputs.Resolutions)
            {
                int pixels = sampling.MaxGroupPixels(source.Height, source.Width, vision.Factor, vision.TemporalPatchSize,
                    policy.MaxImagePixels, policy.MaxImageSide, video);
                rows = Math.Max(rows, pixels / vision.PatchSize / vision.PatchSize);
            }
        }
        if (network?.Gated?.VisionConfig is { } axial && (image || network.Gated.SupportsVideo))
        {
            // Later stages do not download processor metadata. Include its frame ceiling in the assignment.
            if (!image && axial.MaxFrames is { } cap && cap < policy.VideoFramesPerPrompt)
                policy = policy with { VideoFramesPerPrompt = cap };
            rows = inputs.Resolutions.Length == 0 ? axial.ImageGridRows(policy.MaxImagePixels, policy.MaxImageSide, video: !image)
                : inputs.Resolutions.Max(s => axial.ImageGridRows(policy.MaxImagePixels, policy.MaxImageSide, s.Height,
                    s.Width, video: !image));
        }
        return policy with { InputPixels = inputs.SourcePixels, InputGridRows = rows };
    }

    // Measure the media contribution before filtering the worker offers by price. The
    // same bound travels with the assignment so completion cannot read a newer policy.
    internal static PipelineLimits ForRequest(TemplateDefinition definition, PipelineBundle bundle, BoundInputs inputs,
        PipelineLimits policy)
    {
        if (definition.Pipeline == "automatic-speech-recognition")
            AudioAdmission.ValidateLanguage(bundle.Network, inputs);
        policy = AudioAdmission.Measure(bundle.Network, inputs.Waves, policy);
        if (inputs.CompressedAudioFrames != policy.CompressedAudioFrames)
            policy = policy with { CompressedAudioFrames = inputs.CompressedAudioFrames };
        policy = MeasureGrid(bundle.Network, inputs, policy, definition.Pipeline == "image-text-to-text");
        if (!GeneratesFromVisualInput(definition.Pipeline) || bundle.Network is not { } network)
            return policy with { MediaPromptTokens = null };
        int frames = definition.Pipeline == "video-text-to-text" ? policy.VideoFramesPerPrompt : 1;
        int temporalFrames = definition.Pipeline == "video-text-to-text" ? Math.Min(frames, policy.MaxVideoFrames) : 0;
        if (network.GridPrompt is { } grid)
        {
            bool video = temporalFrames > 0;
            var prompt = MediaLayout.ForGrid(grid, video, bundle.Markers);
            long extra = Encoding.UTF8.GetByteCount(prompt.ResolveText(null));
            if (bundle.Markers.HasChatTemplate)
            {
                extra += "<|im_start|>user\n<|im_end|>\n<|im_start|>assistant\n".Length;
                if (bundle.Markers.EmptyThinking) extra += "<think></think>".Length;
            }
            long positions = checked(grid.MediaTokens(GridBounds(grid, video, policy), video) + extra);
            return policy with { MediaPromptTokens = (int)Math.Min(grid.Positions, positions) };
        }
        int markers = network.Hybrid is { } path ? PromptBytes(MediaLayout.ForHybrid(path, bundle.Markers), 0) : 0;
        var hybrid = network.Hybrid == null ? null : Workspace(network.Hybrid, markers, definition.MaxNewTokens,
            policy.PrefillChunkTokens, policy, inputs.MaxBinaryBytes);
        return policy with { MediaPromptTokens = MediaTokens(network, hybrid, frames, temporalFrames, markers, policy.InputGridRows) };
    }

    internal static HybridVisionBounds GridBounds(GridPrompt model, bool video, PipelineLimits policy) =>
        model.MaxGrid(video, policy.MaxImagePixels, policy.MaxImageSide,
            Math.Min(policy.VideoFramesPerPrompt, policy.MaxVideoFrames), policy.InputGridRows);

    internal static int MediaTokens(PipelineNetwork network, HybridWorkspace? hybrid, int frames, int temporalFrames,
        int markerBytes, int inputGridRows = 0)
    {
        if (hybrid != null) return (int)Math.Min(network.Positions, (long)hybrid.MediaTokens + markerBytes);
        if (network.Gated is { VisionConfig: { } vision } gated)
            return (int)Math.Min(network.Positions, temporalFrames > 0
                ? 1L + gated.VideoTokens(temporalFrames, inputGridRows) : 3L + vision.OutputRows(inputGridRows));
        if (network.PatchPrompt is { } patches) return patches.PromptTokens(frames, 0);
        if (network.DualAttention is { } dual) return Math.Min(network.Positions, checked(dual.ImageTokens + 64));
        return network.Positions;
    }

    internal static MediaBudget? Budget(TemplateDefinition definition, BoundInputs inputs, PipelineBundle bundle,
        PipelineLimits policy)
    {
        if (bundle.Network is not { } network || policy.MaxStages < 2) return null;
        var options = definition.Partitioning is { Enabled: true } p ? p : null;
        if (options is { RequestedStageCount: 1 }) return null;
        if (definition.Pipeline == "text2text-generation" && bundle.Decoder?.Config.CrossAttention is { VariableRows: true })
            return Sequence(definition, inputs, bundle, policy);
        if (definition.Pipeline == "automatic-speech-recognition" && bundle.Decoder?.Config.CrossAttention != null)
            return Transcription(definition, inputs, bundle, policy);
        if (definition.Pipeline == "text-to-audio") return Speech(definition, inputs, bundle, policy);
        // Even a single projection can exceed every provider's memory. Prefer the
        // existing local pass when it fits, but retain an independent decoder cut.
        if (bundle.Decoder is not { } decoder ||
            definition.Pipeline is not ("image-text-to-text" or "video-text-to-text" or "audio-text-to-text" or
                "automatic-speech-recognition"))
            return null;
        bool optional = definition.Pipeline == "image-text-to-text" &&
            definition.Inputs.Any(f => f is { Name: "image", Optional: true });
        int maximum = 0, textTokens = 0, projected = inputs.Items.Length;
        bool[]? textOnly = null;
        for (int i = 0; i < inputs.Items.Length; i++)
        {
            var values = inputs.Items[i];
            if (!values.TryGetValue("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.String) continue;
            int length = Encoding.UTF8.GetByteCount(prompt.GetString()!);
            if (length >= ClusterProtocol.ControlBytes) return null;
            if (optional && !values.ContainsKey("image"))
            {
                (textOnly ??= new bool[inputs.Items.Length])[i] = true;
                textTokens = Math.Max(textTokens, ModelRuns.TextPromptLimit(length));
                projected--;
            }
            else maximum = Math.Max(maximum, length);
        }
        if (projected == 0) return null;

        MediaLayout layout;
        int tokens;
        long bytes;
        if (network.Hybrid is { } path && (path.Visual || path.Listening))
        {
            layout = MediaLayout.ForHybrid(path, bundle.Markers);
            var estimate = Workspace(path, PromptBytes(layout, maximum), definition.MaxNewTokens,
                policy.PrefillChunkTokens, policy, inputs.MaxBinaryBytes);
            tokens = estimate.PromptTokens;
            // Each window starts with its own IGPA signature and block number.
            long headers = path.ParallelMedia ? 9L * (policy.MaxParallelWindows - 1) : 0;
            bytes = checked(estimate.Transfers[path.Bridge - 1] + headers);
        }
        else if (network.GridPrompt is { } grid && definition.Pipeline is "image-text-to-text" or "video-text-to-text")
        {
            bool video = definition.Pipeline == "video-text-to-text";
            var bounds = GridBounds(grid, video, policy);
            layout = MediaLayout.ForGrid(grid, video, bundle.Markers);
            tokens = (int)Math.Min(grid.Positions, (long)maximum + policy.MediaPromptTokens!.Value);
            bytes = checked(grid.TransferBytes(grid.Boundary - 1, bounds) +
                9L * (Math.Min(bounds.Groups, policy.MaxParallelWindows) - 1));
        }
        else if (network.PatchPrompt is { } patches && definition.Pipeline is "image-text-to-text" or "video-text-to-text")
        {
            int frames = definition.Pipeline == "video-text-to-text" ? policy.VideoFramesPerPrompt : 1;
            layout = MediaLayout.ForPatches(patches, frames);
            tokens = patches.PromptTokens(frames, maximum);
            bytes = checked(patches.TransferBytes(patches.Boundary - 1, frames) +
                9L * (Math.Min(frames, policy.MaxParallelWindows) - 1));
        }
        else if (network.Gated is { SupportsVideo: true } temporal &&
            definition.Pipeline == "video-text-to-text" && inputs.Items.All(row => row.ContainsKey("video")))
        {
            int frames = Math.Min(policy.VideoFramesPerPrompt, policy.MaxVideoFrames);
            layout = MediaLayout.ForGated(temporal, frames, policy.InputGridRows);
            tokens = (int)Math.Min(layout.Positions, 1L + maximum + temporal.VideoTokens(frames, policy.InputGridRows));
            bytes = checked(temporal.TransferBytes(temporal.Embedding - 1, 0, frames, policy.InputGridRows) +
                9L * (Math.Min(layout.Frames, policy.MaxParallelWindows) - 1));
        }
        else if (network.Gated is { VisionConfig: { } vision } gated &&
            definition.Pipeline == "image-text-to-text")
        {
            layout = MediaLayout.ForGated(gated, inputGridRows: policy.InputGridRows);
            tokens = (int)Math.Min(layout.Positions, 3L + maximum + layout.FixedRows);
            bytes = gated.TransferBytes(gated.Embedding - 1, 0, 0, policy.InputGridRows);
        }
        else return null;
        if (bytes > (long)policy.MaxActivationMiB << 20 || textOnly != null && !layout.SupportsTextOnly) return null;
        return new(decoder, layout, Math.Max(tokens, textTokens), checked(bytes * projected), inputs.Items.Length,
            definition.MaxNewTokens, definition.ContextTokens, definition.Precision,
            options?.TargetStageMemoryBytes ?? 0, definition.WorkerCount) { TextOnly = textOnly };
    }

    // Each recording can require a different number of language generations. A
    // missing duration uses the same conservative estimate as the encoder planner.
    private static MediaBudget? Sequence(TemplateDefinition definition, BoundInputs inputs, PipelineBundle bundle,
        PipelineLimits policy)
    {
        if (bundle.Network is not { Family: PipelineFamily.Sequence } network ||
            bundle.Decoder is not { Config.CrossAttention: { VariableRows: true } source } decoder ||
            source.SourceRows != network.Positions || source.Boundary != network.Blocks - 1 ||
            decoder.Config.HiddenSize != network.Width ||
            TextInputBudget.Measure(network, definition.Pipeline, inputs, policy.MaxEmbeddingTokens,
                policy.MaxParallelWindows) is not { } projected ||
            projected.ActivationBytes > (long)policy.MaxActivationMiB << 20) return null;

        var rows = Math.Min(policy.MaxEmbeddingTokens, source.SourceRows);
        if (rows != source.SourceRows)
            decoder = decoder with { Config = decoder.Config with { CrossAttention = source with { SourceRows = rows } } };
        return Conditional(definition, inputs, decoder, projected.ProjectedBytes, projected.DecoderWindows);
    }

    private static MediaBudget? Transcription(TemplateDefinition definition, BoundInputs inputs, PipelineBundle bundle,
        PipelineLimits policy)
    {
        if (bundle.Network is not { SpeechEncoder.Decoder: true } network ||
            bundle.Decoder is not { Config.CrossAttention: { } source } decoder ||
            source.SourceRows != network.Positions || source.Boundary != network.Blocks - 1 ||
            decoder.Config.HiddenSize != network.Width) return null;
        int window = SpeechWindow.ForInput(network, policy.SpeechEncoderWindowSeconds, policy.SpeechEncoderOverlapMs,
            policy.SpeechFrameTile);
        int fallback = AudioAdmission.Estimate(network, inputs, policy, window).Samples;
        int[] counts = new int[inputs.Items.Length];
        int windows = 0;
        long bytes = 0;
        for (int i = 0; i < inputs.Items.Length; i++)
        {
            var wave = inputs.Waves.Length == inputs.Items.Length ? inputs.Waves[i] : default;
            int samples = wave.Frames > 0
                ? checked((int)WaveformBudget.Resampled(wave.Frames, wave.SampleRate, network.SampleRate)) : fallback;
            if (samples < 1) return null;
            var projection = SpeechTransfers.Projected(network, samples, policy.MaxParallelWindows);
            if (projection.Bytes > (long)policy.MaxActivationMiB << 20) return null;
            if (wave.Frames > 0) counts[i] = projection.Windows;
            windows = checked(windows + projection.Windows);
            bytes = checked(bytes + projection.Bytes);
        }
        return Conditional(definition, inputs, decoder, bytes, windows) with { ExpectedWindows = counts };
    }

    private static MediaBudget Conditional(TemplateDefinition definition, BoundInputs inputs, HubRevision decoder,
        long bytes, int windows)
    {
        var layout = MediaLayout.ForCrossAttention(decoder.Config);
        long target = definition.Partitioning is { Enabled: true } p ? p.TargetStageMemoryBytes : 0;
        return new(decoder, layout, decoder.Config.CrossAttention!.PrefixTokens, bytes, inputs.Items.Length,
            definition.MaxNewTokens, definition.ContextTokens, definition.Precision, target, definition.WorkerCount)
            { SourceWindows = windows };
    }

    // Only the code predictor needs text. The downstream codec receives its own matrix of integer
    // indices per item, using the existing activation transport. A normal VITS model has no such path.
    private static MediaBudget? Speech(TemplateDefinition definition, BoundInputs inputs, PipelineBundle bundle,
        PipelineLimits policy)
    {
        if (bundle.Network?.Hybrid is not { Speaking: true, Model.Codec: { } codec } path ||
            bundle.CodebookDecoder is not { Config.Hybrid.Feedback: { } head } decoder) return null;
        int maximum = 0;
        foreach (var row in inputs.Items)
        {
            if (!row.TryGetValue("text", out var value) || value.ValueKind != JsonValueKind.String) return null;
            maximum = Math.Max(maximum, Encoding.UTF8.GetByteCount(value.GetString()!));
        }
        int frames = (int)Math.Min(Math.Min(head.MaxFrames, definition.MaxNewTokens),
            (long)policy.MaxAudioOutputSeconds * codec.SampleRate / codec.FrameSamples);
        if (frames < 1 || CodebookReceipt.Size(frames, head.Codes.Codebooks) > (long)policy.MaxActivationMiB << 20)
            return null;
        var geometry = Workspace(path, maximum, frames, policy.PrefillChunkTokens, policy, 0);
        return new(decoder, null, geometry.PromptTokens, 0, inputs.Items.Length, frames,
            definition.ContextTokens, definition.Precision, definition.Partitioning is { Enabled: true } p
                ? p.TargetStageMemoryBytes : 0, definition.WorkerCount);
    }

    internal static int PromptBytes(MediaLayout layout, int textBytes)
    {
        if (layout.Kind is not (MediaKind.Audio or MediaKind.Image or MediaKind.Video) ||
            layout.Tiling is { SpecialTokens: false }) return textBytes;
        // The network reserves one position at each boundary. A declared string can consist of
        // several byte-level BPE pieces. The tile bounds already cover the default thumbnail.
        long bytes = textBytes;
        Add(layout.Markers.VisionStartToken, 1);
        Add(layout.Markers.VisionEndToken, 1);
        if (layout.Tiling is { Thumbnail: true }) Add(layout.Markers.ImageThumbnail, ImageTiling.ThumbnailMarker.Length);
        return (int)Math.Min(layout.Positions, bytes);

        void Add(string? value, int reserved)
        {
            if (value == null || bytes >= layout.Positions) return;
            bytes += Math.Max(0, Encoding.UTF8.GetByteCount(value) - reserved);
        }
    }

    internal static string SpeechPrompt(IReadOnlyList<Dictionary<string, JsonElement>> rows) =>
        rows.Count == 1 ? rows[0]["text"].GetString()! :
            string.Join('\n', rows.Select(r => JsonSerializer.Serialize(r["text"].GetString())));

    internal static bool FitsControl(MediaDecoder group, BoundInputs inputs, int windows, IActivationLinkBudget links)
    {
        if (!group.PredictsCodes)
        {
            var layout = group.Layout ?? throw new InvalidDataException("Missing projected input layout.");
            var assignment = new WorkerAssignment(group.Job, 0, Guid.Empty, null, int.MaxValue, int.MaxValue, int.MaxValue);
            if (!ControlPayload.Fits(assignment)) return false;
            int capacity = ControlPayload.MediaTextCapacity(layout, windows, group.Job.Workload.LeaderMediaFileBytes,
                links.MaximumJsonBytes);
            foreach (var row in inputs.Items)
            {
                string? prompt = group.PromptField is { } field && row.TryGetValue(field, out var value)
                    ? value.GetString() : null;
                if (!ControlPayload.FitsText(layout.ResolveText(prompt), capacity)) return false;
            }
            return true;
        }
        if (inputs.Items.Sum(r => (long)Encoding.UTF8.GetByteCount(r["text"].GetString()!)) > ClusterProtocol.ControlBytes)
            return false;
        // The text list is JSONL inside a single control message. Include both rounds of escaping
        // and the assignment itself before choosing this path instead of independent pipeline rows.
        var payload = new WorkerAssignment(group.Job, 0, Guid.Empty, SpeechPrompt(inputs.Items),
            int.MaxValue, int.MaxValue, int.MaxValue);
        return ControlPayload.Fits(payload);
    }

    internal static HybridWorkspace Workspace(HybridPipeline path, int promptBytes, int newTokens, int tile,
        PipelineLimits policy, long binaryBytes) =>
        path.Workspace(promptBytes, newTokens, tile, policy.MaxImagePixels, policy.MaxImageSide,
            policy.MaxVideoFrames, policy.MaxAudioInputSeconds, policy.SpeechFrameTile,
            policy.MaxAudioOutputSeconds, binaryBytes, policy.MinSampleRateHz, policy.MaxSampleRateHz, policy.SourcePixels,
            new(policy.InputGridRows, policy.InputGridGroups, policy.InputGridTotalRows), policy.CompressedAudioFrames,
            policy.AudioSampleLimit);
}
