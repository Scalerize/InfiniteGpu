using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using FeatureMatrixFile = InfiniteGPU.Compute.Models.FeatureMatrixFile;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record PipelineInput(int Position, Dictionary<string, JsonElement> Fields, PipelinePassage? Passage);

/// <summary>Independent rows/passages can start together. Within each, the selected block intervals form a chain.</summary>
internal sealed partial record PipelineSchedule(PipelineStage[] Stages, PipelineInput[] Inputs, PipelineStage? Assembly, int MaxWindows = 1)
{
    internal const decimal Safety = .80m;
    internal MediaDecoder? Decoder { get; init; }
    internal bool ExtendedStreaming { get; init; }
    internal bool RequiresTensorProtocol => ExtendedStreaming || Stages.Any(s => s.Tensor != null);
    internal Guid?[] Preferences { get; init; } = [];
    internal required PipelineRuntimeLimits ExecutionLimits { get; init; }
    internal long PeakBytes => Math.Max(Assembly?.MemoryBytes ?? 0, Stages.Max(s => s.MemoryBytes));
    internal bool Distributed => Assembly != null || Stages.Length > 1;

    internal static PipelineSchedule Create(TemplateDefinition definition, BoundInputs inputs, PipelineBundle bundle,
        PipelineLimits policy, PipelineDevice[] devices, MediaDecoder? decoder = null)
    {
        var options = definition.Partitioning is { Enabled: true } p ? p : null;
        long target = options?.TargetStageMemoryBytes ?? 0;
        try
        {
            bundle = bundle.ForTask(definition.Pipeline ?? bundle.Tag, definition.MaxNewTokens);
            policy = policy.MediaPromptTokens.HasValue ? policy : MediaPlanning.ForRequest(definition, bundle, inputs, policy);
            bool speech = bundle.Layout?.Network.Family == PipelineFamily.Vits;
            int workers = definition.WorkerCount;
            var network = bundle.Layout?.Network;
            var textBudget = TextInputBudget.Measure(network, definition.Pipeline, inputs,
                policy.MaxEmbeddingTokens, policy.MaxParallelWindows);
            int windowsPerItem = 1;
            if (network is { Blocks: >= 3 } && network.IndependentWindows(definition.Pipeline) &&
                (network.Gated == null || definition.MaxNewTokens > 1 || decoder != null))
            {
                int parallel = options?.MicroBatchCount ?? (workers > 0 ? workers : policy.MaxParallelWindows);
                parallel = definition.Pipeline switch
                {
                    "video-text-to-text" when network.Gated is { } gated =>
                        Math.Min(parallel, gated.VideoGroups(Math.Min(policy.VideoFramesPerPrompt, policy.MaxVideoFrames))),
                    "video-text-to-text" => Math.Min(parallel, policy.VideoFramesPerPrompt),
                    _ when textBudget.HasValue => Math.Min(parallel, textBudget.Value.Windows),
                    "sentence-similarity" => Math.Min(parallel, 2),
                    _ => parallel
                };
                windowsPerItem = Math.Clamp(parallel, 1, policy.MaxParallelWindows);
            }
            int requested = options?.RequestedStageCount ?? (speech ? 0 : workers);
            bool forceWindows = windowsPerItem > 1 && (options is { MicroBatchCount: > 1 } || workers > 1);
            if (forceWindows && options is not { RequestedStageCount: > 0 })
                requested = Math.Max(3, requested);
            var sizes = PipelineSizes.Measure(inputs);
            int desiredWindows = windowsPerItem;
            var windows = new int[inputs.Items.Length];
            bool join = false;
            for (int i = 0; i < inputs.Items.Length; i++)
            {
                windows[i] = 1;
                if (!speech) continue;
                string text = inputs.Items[i]["text"].GetString()!;
                int count = SpeechText.Split(text, policy.SpeechWindowCharacters).Count();
                int desired = options is { MicroBatchCount: > 1 } ? options.MicroBatchCount :
                    workers > 0 ? workers : Math.Min(policy.AutoSpeechWorkers,
                        1 + Math.Max(0, count - 1) / policy.SpeechWindowsPerWorker);
                windows[i] = Math.Max(1, Math.Min(desired, count));
                join |= windows[i] > 1;
            }
            int assemblies = join ? inputs.Items.Length : 0;
            long passages = windows.Sum(n => (long)n);
            bool canDefer = network != null && decoder == null && definition.Partitioning is not { Enabled: false };
            int preview = requested;
            if (canDefer && devices.Length == 0 && requested == 0 && target == 0 && passages > 0)
            {
                // Reserve one final join per original example. The voice model
                // runs once per passage, including after an offline preview.
                int limit = (int)Math.Min(policy.MaxStages, (policy.MaxStageRuns - assemblies) / passages);
                if (limit > 0 && bundle.Layout!.Blocks.Length > limit) preview = limit;
            }
            var preference = options?.Guidance ?? GuidancePreference.Serial;
            var placement = PlanStages(bundle, sizes, preview, target, policy, definition.Pipeline,
                windowsPerItem, devices, definition.MaxNewTokens, decoder, textBudget, preference, inputs.Items.Length);
            var (stages, preferences, executionLimits, extended) = placement;
            if (target > 0 && stages.Any(stage => stage.MemoryBytes > target))
                throw new AdmissionException(422, "A stage requires more memory than the configured per-stage limit.");
            if (stages.Length < 3) windowsPerItem = 1;
            var rows = new List<PipelineInput>(inputs.Items.Length);
            long runs = checked(passages * stages.Length + assemblies + (placement.Guidance?.PairedStages ?? 0));
            int projected = decoder?.TextOnly?.Count(text => !text) ?? inputs.Items.Length;
            if (decoder != null) runs = checked((long)projected * (stages.Length - 1) + decoder.Job.Layers.Length);
            windowsPerItem = LimitWindows(stages.Length, projected, runs, windowsPerItem, policy);
            for (int i = 0; i < inputs.Items.Length; i++)
            {
                if (!join)
                {
                    rows.Add(new(i, inputs.Items[i], null));
                    continue;
                }
                var item = inputs.Items[i];
                var passage = new PipelinePassage(i, inputs.Items.Length, rows.Count, windows[i]);
                string text = item["text"].GetString()!;
                var parts = SpeechText.Split(text, policy.SpeechWindowCharacters);
                int remaining = parts.Count();
                using var iterator = parts.GetEnumerator();
                for (int j = 0; j < passage.Count; j++)
                {
                    int take = 1 + Math.Max(0, remaining - 1) / (passage.Count - j);
                    var fields = new Dictionary<string, JsonElement>(item);
                    var slice = new string[take];
                    for (int k = 0; k < take; k++)
                    {
                        if (!iterator.MoveNext()) throw new AdmissionException(422, "Missing speech input.");
                        slice[k] = iterator.Current;
                    }
                    // Preserve window boundaries so a change of worker count never changes phonemes or noise seeds.
                    fields["text"] = JsonSerializer.SerializeToElement(slice);
                    rows.Add(new(i, fields, passage));
                    remaining -= take;
                }
            }
            return new(stages, rows.ToArray(), AssemblyStage(assemblies, policy), windowsPerItem)
            {
                Preferences = preferences, ExecutionLimits = executionLimits, Decoder = decoder, ExtendedStreaming = extended,
                Guidance = placement.Guidance,
                Deferred = canDefer && (devices.Length == 0 || !join && stages.Length == 1 && !extended)
                    ? new(sizes, requested, target, desiredWindows, textBudget, executionLimits)
                        { AssemblyItems = assemblies, Guidance = preference } : null
            };
        }
        catch (StageCapacityException e) when (e.Stage.Range.Count > 1)
        {
            throw new AdmissionException(422, $"Blocks {e.Block + 1}–{e.Stage.Range.End} must stay together to respect " +
                $"TaskLimits:Pipelines:MaxActivationMiB. They need {(e.Stage.MemoryBytes + 1048575) >> 20} MiB " +
                "on one PC and enough disk space for their weights.");
        }
        catch (StageCapacityException e) when (target > 0 && e.Stage.MemoryBytes > target)
        {
            throw new AdmissionException(422, $"Block {e.Block + 1} needs at least " +
                $"{(e.Stage.MemoryBytes + 1048575) >> 20} MiB. Increase the per-stage memory limit or use automatic sizing.");
        }
        catch (StageCapacityException e)
        {
            throw new AdmissionException(503, CapacityMessage(e));
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        {
            throw new AdmissionException(422, "This partition does not fit the model or the configured pipeline limits.");
        }
    }

    internal static string CapacityMessage(StageCapacityException error)
    {
        static long MiB(long bytes) => bytes == 0 ? 0 : 1 + ((bytes - 1) >> 20);
        long memory = error.Stage.MemoryBytes;
        long disk = error.RequiredDisk;
        bool shortRam = memory > error.MaximumMemory;
        bool shortDisk = disk > error.MaximumDisk;
        string block = $"Block {error.Block + 1}";
        if (shortRam && !shortDisk)
            return $"{block} needs {MiB(memory)} MiB of usable RAM. " +
                $"Available PCs offer up to {error.MaximumMemory >> 20} MiB after reserves. Free RAM or add a compatible PC.";
        if (shortDisk && !shortRam)
            return $"{block} needs {MiB(disk)} MiB of usable storage. " +
                $"Available PCs offer up to {error.MaximumDisk >> 20} MiB. Free disk space or increase the cache allowance.";
        return $"{block} needs {MiB(memory)} MiB of usable RAM and {MiB(disk)} MiB of storage on the same PC. " +
            (shortRam ? "Both exceed the available capacity." : "No available PC has both resources together.");
    }

    private sealed record StagePlan(PipelineStage[] Stages, Guid?[] Preferences, PipelineLimits Limits,
        bool ExtendedStreaming = false)
    {
        internal GuidanceQuote? Guidance { get; init; }
    }

    private static StagePlan PlanStages(PipelineBundle bundle, PipelineSizes inputs, int requested, long target,
        PipelineLimits policy, string? task, int parallelWindows, PipelineDevice[] devices, int maxNewTokens, MediaDecoder? decoder,
        TextInputBudget? textBudget, GuidancePreference guidance = GuidancePreference.Serial, int items = 1)
    {
        if (guidance != GuidancePreference.Serial && (!bundle.RequiresComponentRuntime || decoder != null ||
            parallelWindows != 1 || bundle.Layout?.Diffusion?.SupportsPairedGuidance(task) != true))
            throw new AdmissionException(422, "The selected worker profile does not support paired guidance.");
        if (policy.Adapter != null && policy.Adapter != bundle.Adapter)
            throw new AdmissionException(422, "The selected adapter changed since inspection.");
        if (bundle.Adapter != null) policy = policy with { Adapter = bundle.Adapter };
        // A worker only needs references used by this checkpoint. Other server pins are irrelevant to its lease.
        if (policy.PinnedComponents.Count > 0 || bundle.ComponentPins.Count > 0)
        {
            var required = bundle.Files.Where(f => f.Component != null).Select(f => f.Component!).ToHashSet();
            var pins = policy.PinnedComponents.Where(p =>
                p.Key == bundle.Network?.Triplane?.ImageRepository ||
                required.Any(c => p.Value == $"{c.Repository}@{c.Revision}/{c.File}"))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            foreach (var (component, reference) in bundle.ComponentPins)
            {
                if (policy.PinnedComponents.TryGetValue(component, out var configured) &&
                    !reference.Equals(configured, StringComparison.OrdinalIgnoreCase))
                    throw new AdmissionException(422, "A configured base revision differs from this model's inspected version.");
                pins[component] = reference;
            }
            policy = policy with { PinnedComponents = pins };
        }
        long runtime = (long)policy.RuntimeMiB << 20;
        if (bundle.Layout is not { } layout)
        {
            if (requested > 1) throw new AdmissionException(422, "This model has no layer partition layout.");
            return new([new(0, 1, checked(runtime + bundle.Bytes * 2 + inputs.MaxBinaryBytes), bundle.Bytes)], [], policy);
        }

        layout = layout.ForProgram(bundle.Program).WithAllocationMargin(policy.AllocationMarginPercent);
        int tokens = inputs.TextBytes;
        int promptBytes = layout.Network.Hybrid is { } mediaPath
            ? MediaPlanning.PromptBytes(MediaLayout.ForHybrid(mediaPath, bundle.Markers), tokens) : tokens;
        int labelCount = layout.Network.Windows == null && layout.Network.Contrastive == null &&
            layout.Network.SequenceClassifier == null ? 0 : inputs.Labels;
        int frames = task == "video-text-to-text" ? policy.VideoFramesPerPrompt : 1;
        int temporalFrames = task == "video-text-to-text" && layout.Network.Gated != null
            ? Math.Min(frames, policy.MaxVideoFrames) : 0;
        if (layout.Network.Gated is { VisionConfig: { } tower } gated)
        {
            layout = gated.RetainMedia(layout, policy.InputGridRows, temporalFrames, policy.SourcePixels,
                (long)policy.VideoCodecMiB << 20);
            long side = (long)tower.PosEmbWidth * tower.PatchSize;
            if (policy.InputGridRows == 0 && (side > policy.MaxImageSide || side * side > policy.MaxImagePixels))
                throw new AdmissionException(422, "The model exceeds the configured image resolution.");
            if (layout.Feedback is { } feedback)
            {
                int media = temporalFrames > 0 ? gated.VideoTokens(temporalFrames, policy.InputGridRows) :
                    checked(tower.OutputRows(policy.InputGridRows) + 2);
                layout = layout with { Feedback = feedback with { MediaTokens = media } };
            }
        }
        if (layout.Network.PatchPrompt is { } gridPrompt && (gridPrompt.ImageSize > policy.MaxImageSide ||
            (long)gridPrompt.ImageSize * gridPrompt.ImageSize > policy.MaxImagePixels))
            throw new AdmissionException(422, "The model exceeds the configured image resolution.");
        var gridBounds = layout.Network.GridPrompt is { } dynamicGrid
            ? MediaPlanning.GridBounds(dynamicGrid, task == "video-text-to-text", policy) : default;
        int sequence = layout.Network.Family switch
        {
            PipelineFamily.Encoder or PipelineFamily.Sequence when textBudget.HasValue => textBudget.Value.Longest,
            PipelineFamily.Hybrid => checked(tokens + 2),
            _ when layout.Network.GridPrompt is { } gridModel => (int)Math.Min(gridModel.Positions,
                (long)tokens + (policy.MediaPromptTokens ?? gridModel.Positions)),
            _ when layout.Network.PatchPrompt is { } prompt => prompt.PromptTokens(frames, tokens),
            // Paired sequences also contain a question or hypothesis assembled by the worker.
            _ when task == "question-answering" => Math.Min(layout.Network.Positions, policy.MaxQuestionTokens),
            _ when task == "document-question-answering" => Math.Min(layout.Network.Positions, policy.MaxDocumentTokens),
            _ when task == "zero-shot-classification" => Math.Min(layout.Network.Positions, policy.MaxEmbeddingTokens),
            PipelineFamily.SpeechEncoder => layout.Network.Positions,
            PipelineFamily.Causal when layout.Feedback != null => checked(tokens + 2),
            PipelineFamily.AudioFeatures or PipelineFamily.Conformer => SpeechWindow.FrameLimit(
                policy.SpeechEncoderWindowSeconds, layout.Network.SampleRate, layout.Network.Hop) + 1,
            PipelineFamily.Vision when layout.Network.Depth is { Backbone: { } backbone } depth =>
                checked(backbone.Prefix + Math.Min(policy.DepthInputPixels, policy.MaxImagePixels) /
                    depth.PatchSize / depth.PatchSize),
            PipelineFamily.Vision or PipelineFamily.DualEncoder or PipelineFamily.VisionLanguage or PipelineFamily.Blip or
                PipelineFamily.Spatial => layout.Network.Positions,
            _ => Math.Min(checked(tokens + 2), policy.MaxEmbeddingTokens)
        };
        if (layout.Network.RecurrentVideo is { } video && (video.NumFrames > policy.MaxVideoFrames ||
            video.ImageSize > policy.MaxImageSide || (long)video.ImageSize * video.ImageSize > policy.MaxImagePixels))
            throw new AdmissionException(422, "The model exceeds the configured frame count or resolution.");
        if (layout.Network.PatchVideo is { } clip && (clip.NumFrames > policy.MaxVideoFrames ||
            clip.ImageSize > policy.MaxImageSide || (long)clip.ImageSize * clip.ImageSize > policy.MaxImagePixels))
            throw new AdmissionException(422, "The model exceeds the configured frame count or resolution.");
        if (layout.Network.Spatial?.Image is { } image && (image.Width > policy.MaxImageSide ||
            image.Height > policy.MaxImageSide || (long)image.Width * image.Height > policy.MaxImagePixels))
            throw new AdmissionException(422, "The model exceeds the configured image resolution.");
        if (layout.Network.Triplane is { } field)
        {
            if (field.ImageSize > policy.MaxImageSide || (long)field.ImageSize * field.ImageSize > policy.MaxImagePixels)
                throw new AdmissionException(422, "The model exceeds the configured image resolution.");
            field.MeshSide(policy.MeshResolution);
        }
        if (layout.Network.ImageLayers?.Input is { } input && (input.Width > policy.MaxImageSide ||
            input.Height > policy.MaxImageSide || (long)input.Width * input.Height > policy.MaxImagePixels) ||
            layout.Network.DualAttention is { } dual && (dual.Width > policy.MaxImageSide ||
            dual.Height > policy.MaxImageSide || (long)dual.Width * dual.Height > policy.MaxImagePixels) ||
            layout.Network.DepthwiseImage is { } map && (map.Width > policy.MaxImageSide ||
            map.Height > policy.MaxImageSide || (long)map.Width * map.Height > policy.MaxImagePixels) ||
            layout.Network.ResidualImage is { } residual && (residual.Width > policy.MaxImageSide ||
            residual.Height > policy.MaxImageSide || (long)residual.Width * residual.Height > policy.MaxImagePixels) ||
            layout.Network.Mobile is { } mobile && (mobile.Width > policy.MaxImageSide ||
            mobile.Height > policy.MaxImageSide || (long)mobile.Width * mobile.Height > policy.MaxImagePixels) ||
            layout.Network.Windows is { Acoustic: false } windows && (windows.Resolution > policy.MaxImageSide ||
            (windows.Image?.Width ?? windows.Resolution) > policy.MaxImageSide ||
            (long)windows.Resolution * (windows.Image?.Width ?? windows.Resolution) > policy.MaxImagePixels) ||
            layout.Network.AxialImage is { } axial && (axial.Width > policy.MaxImageSide ||
            axial.Height > policy.MaxImageSide || (long)axial.Width * axial.Height > policy.MaxImagePixels) ||
            layout.Network.PatchImage is { } grid && (grid.ImageSize > policy.MaxImageSide ||
            grid.Height > policy.MaxImageSide || grid.Pixels > policy.MaxImagePixels))
            throw new AdmissionException(422, "The model exceeds the configured image resolution.");
        var diffusion = layout.Diffusion is { } geometry
            ? EstimateRender(geometry, inputs.MaxBinaryBytes, policy, task) : null;
        long disk = ScratchDisk(policy);
        if (layout.Network.Vocoder is { ElementsPerFrame: > 0, Bands: null })
        {
            var capacity = new DevicePlanner(layout, runtime, [], devices, disk, inputs.MaxBinaryBytes);
            int tile = PipelinePlanner.FrameTile(layout.Network, policy.SpeechFrameTile,
                capacity.ScratchCapacity(layout.Blocks.Length - 1, target));
            if (tile != policy.SpeechFrameTile) policy = policy with { SpeechFrameTile = tile };
        }
        bool audioTiles = layout.Network.CodecEncoder != null || layout.Network.Vocoder.Bands != null;
        bool audio = layout.Network.Hybrid == null && inputs.Audio;
        int windowSamples = audio ? SpeechWindow.ForInput(layout.Network,
            policy.SpeechEncoderWindowSeconds, policy.SpeechEncoderOverlapMs, policy.SpeechFrameTile) : 0;
        var waveform = audio ? InputBudget(windowSamples) : default;
        long residentInputBytes = windowSamples > 0 ? 0 : inputs.MaxBinaryBytes;
        // Variable-length encoders retain only one input window. Padded encoders still need all fixed positions.
        if (windowSamples > 0 && layout.Network.Family is PipelineFamily.AudioFeatures or PipelineFamily.Conformer)
            sequence = Math.Min(sequence, checked(2 + (waveform.Samples - 1) / layout.Network.Hop));
        var generation = new GenerationBudget(sequence, maxNewTokens, audioTiles ? policy.SpeechFrameTile : policy.PrefillChunkTokens)
            { Labels = labelCount };
        var speechTransfers = audio ? SpeechTransfers.Measure(layout.Network, waveform.Samples,
            policy.SpeechEncoderWindowSeconds, policy.SpeechEncoderOverlapMs, parallelWindows) : null;
        var encoder = WaveformEncoderBudget(generation.PrefillChunkTokens);
        var workspace = Workspace(generation.PrefillChunkTokens, out var hybrid);
        bool codec = decoder is { PredictsCodes: true };
        int offset = codec ? 1 : 0;
        int boundary = decoder?.Layout?.Boundary ?? layout.Blocks.Length;
        var linear = codec ? layout.Codec() : decoder == null ? layout : layout.Encoder(boundary);
        int roomForStages = policy.MaxStages - (decoder == null ? 0 : 1);
        int linearCount = Math.Clamp(requested - (decoder == null ? 0 : 1), 0, linear.Blocks.Length);
        if (!codec && decoder != null && parallelWindows > 1 && boundary > 1 && devices.Length > 1 && roomForStages >= 2)
            linearCount = Math.Max(2, linearCount);
        var planner = new DevicePlanner(linear, runtime, Slice(workspace), devices, disk, inputs.MaxBinaryBytes);
        var selection = layout.Network.Vocoder.Bands != null
            ? planner.PlanVocoder(target, linearCount, roomForStages, generation, tile => Workspace(tile, out _))
            : planner.PlanWithTiles(target, linearCount, roomForStages, parallelWindows,
                generation, tile => Slice(Workspace(tile, out _)), Boundary, policy.WindowSearchSteps,
                (long)policy.MaxActivationMiB << 20);
        var placements = selection.Stages;
        if (selection.PrefillChunkTokens != generation.PrefillChunkTokens)
        {
            if (guidance != GuidancePreference.Serial)
                planner = new DevicePlanner(linear, runtime, Slice(Workspace(selection.PrefillChunkTokens, out _)),
                    devices, disk, inputs.MaxBinaryBytes);
            policy = audioTiles ? policy with { SpeechFrameTile = selection.PrefillChunkTokens }
                : policy with { PrefillChunkTokens = selection.PrefillChunkTokens };
            encoder = WaveformEncoderBudget(selection.PrefillChunkTokens);
        }

        var pairing = PairGuidance(placements, planner, layout.Diffusion, diffusion, policy, task, devices, target, guidance, items);
        placements = pairing.Stages;

        // DevicePlanner operates on the linear slice. Restore checkpoint block numbers before
        // measuring the transfer boundary and materializing the worker's actual weight ranges.
        var plan = placements.Select(p => p.Stage).ToArray();
        foreach (var stage in plan.AsSpan(0, decoder?.Layout != null ? plan.Length : plan.Length - 1))
        {
            int block = offset + stage.Range.End - 1;
            // Each boundary carries the output of the final block in the stage, including frame headers.
            long payload = Payload(block);
            if (payload > ((long)policy.MaxActivationMiB << 20))
                throw new AdmissionException(422, "Intermediate tensors exceed TaskLimits:Pipelines:MaxActivationMiB.");
        }
        long rows = diffusion == null ? sequence : Math.Max(sequence, policy.DiffusionTextLength);
        var stages = placements.Select(placement =>
        {
            var p = placement.Stage;
            long room = Math.Min(placement.MemoryLimit - p.MemoryBytes, (long)policy.MatrixWorkspaceMiB << 20);
            long extra = p.Range.Section == null && placement.StreamFromBytes == 0 && policy.MatrixRelativeTolerance > 0
                ? linear.MatrixWorkspace(p.Range, rows, room) : 0;
            return new PipelineStage(offset + p.Range.Start, p.Range.Count, checked(p.MemoryBytes + extra), p.DownloadBytes, extra)
            {
                StreamFromBytes = placement.StreamFromBytes,
                Guidance = pairing.Pairs.GetValueOrDefault(p.Range.Start),
                Tensor = p.Range.Section is { } section
                    ? new(section.Attention, section.First, section.Count, section.Total) : null
            };
        }).ToArray();
        var preferences = placements.Select(p => p.PreferredDevice).ToArray();
        if (decoder != null)
        {
            // One logical stage preserves the original boundary for the linear worker. Dispatch
            // creates a separate reservation for each peer in this recurrent group.
            var group = new PipelineStage(codec ? 0 : boundary, codec ? 1 : layout.Blocks.Length - boundary,
                decoder.PeakBytes, decoder.DiskBytes);
            stages = codec ? [group, .. stages] : [.. stages, group];
            preferences = codec ? [decoder.Preferred[0], .. preferences] : [.. preferences, decoder.Preferred[0]];
        }
        if (stages.Any(s => s.Tensor != null || s.Guidance != null) &&
            new PipelinePartition(stages).ValidateStages() != layout.Blocks.Length)
            throw new InvalidDataException("Incomplete pipeline stage chain.");
        return new(stages, preferences, policy, placements.Any(p => p.ExtendedStreaming)) { Guidance = pairing.Summary };

        long[] Slice(long[] all) => decoder == null ? all : all[offset..boundary];

        long? Boundary(int index) => Payload(offset + index);

        WaveformBudget InputBudget(int samples) => AudioAdmission.Estimate(layout.Network, inputs.MaxBinaryBytes, policy, samples);

        CodecBudget? WaveformEncoderBudget(int tile) => layout.Network.CodecEncoder?.Budget(
            waveform.Samples, tile, residentInputBytes, parallelWindows);

        long? VocoderPayload(int block)
        {
            if (layout.Network.Vocoder.Bands is not { } bands) return null;
            int band = block - layout.Network.Layers - 1;
            if ((uint)band >= bands.Length) return null;
            long frames = Math.Min((long)policy.MaxAudioOutputSeconds * layout.Network.SampleRate,
                (((long)policy.MaxOutputMiB << 20) - PcmWave.HeaderSize) / sizeof(short)) / layout.Network.Hop;
            return bands[band].MaximumTransfer(frames, policy.SpeechFrameTile, (long)policy.MaxActivationMiB << 20);
        }

        long Payload(int block) => hybrid?.Transfers[block] ?? encoder?.Transfers[block] ?? speechTransfers?[block]
            ?? textBudget?.ActivationBytes
            ?? VocoderPayload(block)
            ?? layout.Network.Spatial?.TransferBytes(block, policy.MaxOutputMiB)
            ?? layout.Network.Gated?.TransferBytes(block, sequence, temporalFrames, policy.InputGridRows)
            ?? layout.Network.PatchPrompt?.TransferBytes(block, frames)
            ?? layout.Network.GridPrompt?.TransferBytes(block, gridBounds)
            ?? layout.Network.Triplane?.TransferBytes(block)
            ?? layout.Network.RecurrentVideo?.TransferBytes(block)
            ?? layout.Network.PatchVideo?.TransferBytes(block, parallelWindows)
            ?? layout.Network.DepthwiseImage?.TransferBytes(block)
            ?? layout.Network.ResidualImage?.TransferBytes(block)
            ?? layout.Network.Mobile?.TransferBytes(block)
            ?? layout.Network.Pyramid?.TransferBytes(block)
            ?? layout.Network.Depth?.TransferBytes(block, Math.Min(policy.DepthInputPixels, policy.MaxImagePixels))
            ?? layout.Network.AxialImage?.TransferBytes(block)
            ?? layout.Network.PatchImage?.TransferBytes(block)
            ?? layout.Network.DualAttention?.TransferBytes(block)
            ?? layout.Network.Contrastive?.TransferBytes(block, labelCount)
            ?? layout.Network.Windows?.TransferBytes(block, labelCount, policy.MaxEmbeddingTokens)
            ?? layout.Network.PatchDetection?.TransferBytes(block, policy.MaxImagePixels, policy.MaxImageSide)
            ?? diffusion?.TransferBytes(block) ?? 0L;

        long[] Workspace(int tile, out HybridWorkspace? path)
        {
            var model = layout.Network;
            path = model.Hybrid == null ? null :
                MediaPlanning.Workspace(model.Hybrid, promptBytes, maxNewTokens, tile, policy, inputs.MaxBinaryBytes);
            var render = layout.Diffusion != null && tile != policy.PrefillChunkTokens
                ? EstimateRender(layout.Diffusion, inputs.MaxBinaryBytes, policy with { PrefillChunkTokens = tile }, task)
                : diffusion;
            var peak = path?.Peak ?? (tile == generation.PrefillChunkTokens ? encoder : WaveformEncoderBudget(tile))?.Peaks.ToArray()
                ?? render?.PeakBytes.ToArray() ??
                model.Gated?.Workspace(sequence, inputs.MaxBinaryBytes, tile, policy.InputGridRows, temporalFrames,
                    policy.SourcePixels) ??
                model.Spatial?.Workspace(tile, policy.MaxOutputMiB, policy.SourcePixels, inputs.MaxBinaryBytes,
                    layout.Blocks[0].Resident)
                ?? model.Triplane?.Workspace(tile, policy.SourcePixels, inputs.MaxBinaryBytes,
                    layout.Blocks[0].Resident, policy.MeshResolution)
                ?? model.RecurrentVideo?.Workspace(inputs.MaxBinaryBytes, policy.SourcePixels)
                ?? model.ImageLayers?.Workspace(inputs.MaxBinaryBytes, policy.SourcePixels)
                ?? model.PatchVideo?.Workspace(tile, inputs.MaxBinaryBytes, policy.SourcePixels, task == "video-feature-extraction")
                ?? model.DepthwiseImage?.Workspace(inputs.MaxBinaryBytes, policy.SourcePixels, tile, task == "image-feature-extraction")
                ?? model.ResidualImage?.Workspace(inputs.MaxBinaryBytes, policy.SourcePixels, task == "image-feature-extraction")
                ?? model.Mobile?.Workspace(inputs.MaxBinaryBytes, policy.SourcePixels, task == "image-feature-extraction", tile)
                ?? (model.Windows?.Image == null ? null : model.Windows.ImageWorkspace(
                    inputs.MaxBinaryBytes, policy.SourcePixels, tile, task == "image-feature-extraction"))
                ?? model.AxialImage?.Workspace(tile, inputs.MaxBinaryBytes, policy.SourcePixels)
                ?? model.PatchPrompt?.Workspace(model, frames, tile, inputs.MaxBinaryBytes, policy.SourcePixels)
                ?? model.GridPrompt?.Workspace(gridBounds, policy.SourcePixels, tile, inputs.MaxBinaryBytes)
                ?? model.PatchImage?.Workspace(inputs.MaxBinaryBytes, policy.SourcePixels, tile, task == "image-feature-extraction")
                ?? model.DualAttention?.Workspace(inputs.MaxBinaryBytes, policy.SourcePixels, tile, maxNewTokens)
                ?? model.Contrastive?.Workspace(tile, labelCount, inputs.MaxBinaryBytes, policy.SourcePixels)
                ?? model.PatchDetection?.Workspace(inputs.MaxBinaryBytes, policy.MaxImagePixels, policy.MaxImageSide, tile, policy.SourcePixels)
                ?? model.Depth?.Workspace(model, Math.Min(policy.DepthInputPixels, policy.MaxImagePixels),
                    policy.SourcePixels, inputs.MaxBinaryBytes, tile, policy.MaxImageSide)
                ?? model.Pyramid?.Workspace(policy.SourcePixels, inputs.MaxBinaryBytes, tile)
                ?? model.Spectrogram?.Workspace(model, tile)
                ?? model.SpeechEncoder?.Workspace(model, residentInputBytes, tile)
                ?? model.Windows?.Workspace(labelCount, residentInputBytes, policy.MaxEmbeddingTokens)
                ?? model.TextEncoder?.Workspace(model, sequence, tile, inputs.MaxBinaryBytes)
                ?? PipelinePlanner.EstimateWorkspace(layout, sequence, policy.SpeechWindowCharacters,
                    audioTiles ? tile : policy.SpeechFrameTile, residentInputBytes);
            // Metadata already includes the serialized tokenizer. Reserve expansion only where it is opened.
            for (int i = 0; i < peak.Length; i++)
                peak[i] = checked(peak[i] + bundle.VocabularyFor(new(i, 1)) * policy.VocabularyExpansion);
            if (audio)
            {
                var live = model.CodecEncoder is { } channels && tile != generation.PrefillChunkTokens
                    ? InputBudget(channels.InputWindow(tile)) : waveform;
                long filter = model.Windows?.AudioWorkspace(waveform.Samples, policy.SpeechFrameTile) ?? 0;
                peak[0] = checked(peak[0] + live.BufferBytes * (model.CodecEncoder?.Channels ?? 1) + filter);
            }
            if (task == "text-to-audio" && path == null)
                peak[0] = checked(peak[0] + ((long)policy.SpeechPreprocessingMiB << 20));
            if (task == "audio-feature-extraction")
                peak[^1] = checked(peak[^1] + FeatureMatrixFile.WorkspaceBytes);
            long codec = (long)policy.VideoCodecMiB << 20;
            if (temporalFrames == 0 && inputs.Video) peak[0] = checked(peak[0] + codec);
            if (task is "text-to-video" or "image-to-video") peak[^1] = checked(peak[^1] + codec);
            return peak;
        }
    }

    internal static long ScratchDisk(PipelineRuntimeLimits limits) =>
        checked(((long)limits.MaxOutputMiB + 2L * limits.MaxActivationMiB) << 20);

    private static RenderExtent RenderSize(PipelineRuntimeLimits policy, string? task)
    {
        bool video = task is "text-to-video" or "image-to-video";
        return new RenderExtent(video ? policy.DiffusionVideoWidth : policy.DiffusionImageWidth,
            video ? policy.DiffusionVideoHeight : policy.DiffusionImageHeight, video ? policy.DiffusionVideoFrames : 1,
            policy.DiffusionTextLength, task is "image-to-video" or "image-to-image");
    }

    private static DiffusionWorkspace EstimateRender(DiffusionLayout geometry, long binaryBytes,
        PipelineLimits policy, string? task)
    {
        bool video = task is "text-to-video" or "image-to-video";
        var size = RenderSize(policy, task);
        if (size.Width > policy.MaxImageSide || size.Height > policy.MaxImageSide ||
            (long)size.Width * size.Height > policy.MaxImagePixels || size.Frames > policy.MaxVideoFrames ||
            video && ((size.Width | size.Height) & 1) != 0)
            throw new AdmissionException(422, "Render dimensions exceed the configured image or video limits.");
        try { return geometry.Estimate(size, binaryBytes, policy.PrefillChunkTokens, policy.SourcePixels); }
        catch (ArgumentException)
        {
            throw new AdmissionException(422, "Render dimensions must match the model’s compression and patch sizes.");
        }
    }
}
