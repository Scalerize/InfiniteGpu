using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private async Task<PipelineFile[]> SelectWeightsAsync(string repository, PublicRepository manifest,
        IReadOnlyList<PipelineFile> selected, HubReadPolicy policy, CancellationToken ct)
    {
        // Only local, fixed names reach the sandbox. A custom name on the Hub is never used as a path on disk.
        var candidates = manifest.Files.Where(f => IsRepositoryPath(f.Remote) &&
            f.Remote.EndsWith(".safetensors", StringComparison.Ordinal)).ToArray();
        if (candidates.Length == 0)
        {
            bool flax = Flax.HasSource(manifest.Files);
            bool keras = Keras.HasSource(manifest.Files) || manifest.Files.Any(f => !f.Remote.Contains('/') &&
                f.Remote.EndsWith(Keras.Extension, StringComparison.Ordinal));
            // A worker with a pinned portable directory must replay that directory.
            // Probing an unrelated .bin here reads weights even if the directory is corrupt.
            bool portable = policy.CheckpointHeaders is { Count: > 0 } headers && headers.Keys.All(IsConverted);
            if (selected.Any(IsWeight) && !portable)
            {
                var native = SelectCheckpoint(selected.Where(IsWeight).ToArray()).ToArray();
                // A portable array file has a direct index. Prefer it over a legacy torch.save
                // stream when available, since the latter needs a separate scan of the storage keys.
                if (!flax && !keras || policy.CheckpointHeaders?.ContainsKey(native[0].Remote) == true ||
                    await IsZipAsync(repository, manifest.Revision, native[0], ct)) return native;
            }
            if (flax)
                return await SelectConvertedAsync(repository, manifest, policy, Flax, ct);
            if (keras)
                return await SelectConvertedAsync(repository, manifest, policy, Keras, ct);
            var archives = manifest.Files.Where(f => !f.Remote.Contains('/') && IsRepositoryPath(f.Remote) &&
                (f.Remote.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) ||
                 f.Remote.EndsWith(".pth", StringComparison.OrdinalIgnoreCase) ||
                 f.Remote.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase))).ToArray();
            if (archives.Length != 1) throw new NotSupportedException(TensorProgram.Incomplete);
            return [archives[0] with { Name = "pytorch_model.bin" }];
        }
        var canonical = candidates.SingleOrDefault(f => f.Remote == "model.safetensors");
        if (canonical != null) return [canonical];
        var index = SnapshotIndex(manifest);
        if (index != null) return await IndexedWeightsAsync(repository, manifest, candidates, index, policy, ct);
        var whole = candidates.Where(f => !f.Remote.Contains('/') && !HubReference.IsNumberedWeight(f.Remote))
            .ToArray();
        if (whole.Length == 1) return [whole[0] with { Name = "model.safetensors" }];
        if (whole.Length == 0 && candidates.Length == 1 && !HubReference.IsNumberedWeight(candidates[0].Remote))
            return [candidates[0] with { Name = "model.safetensors" }];
        var numbered = selected.Where(f => f.Name.EndsWith(".safetensors", StringComparison.Ordinal)).ToArray();
        if (numbered.Length != 0) return SelectCheckpoint(numbered).ToArray();
        throw new NotSupportedException("This repository has multiple checkpoints. Choose one with a model index.");
    }

    private async Task<bool> IsZipAsync(string repository, string revision, PipelineFile file, CancellationToken ct)
    {
        var signature = new byte[4];
        if (file.Bytes < signature.Length) return false;
        await ReadRangeAsync(HubLocation.Parse(repository).Resolve(revision, file.Remote), 0, signature, file.Bytes, ct);
        return signature.AsSpan().SequenceEqual("PK\u0003\u0004"u8);
    }

    private async Task<PipelineBundle> DescribeAsync(PipelineBundle bundle, JsonElement config, HubReadPolicy policy,
        CancellationToken ct, WeightSlice[]? index = null, JsonElement? audioCodec = null)
    {
        if (config.ValueKind != JsonValueKind.Object || !config.EnumerateObject().Any())
            throw new NotSupportedException(TensorProgram.Missing);
        var files = bundle.Files.ToList();
        var tensors = index == null ? await ReadHeadersAsync(bundle, policy, ct, config, catalog: files)
            : JoinedProjections.Expand(index, description: config);
        var spec = TensorSchema.Bind(config, tensors, audioCodec);
        spec = spec with { Program = spec.Program.WithDeclaredTask(bundle.Tag) };
        var network = spec.Network;
        if (network.Waveform is { Vocabulary: > 0 } waveform &&
            !await SelectCtcSourceAsync(bundle, files, config, waveform.Vocabulary, policy, ct))
        {
            var tasks = spec.Program.Tasks.Where(t => t != "automatic-speech-recognition").ToArray();
            spec = spec with { Program = spec.Program with { Tasks = tasks } };
            network = network with { Waveform = waveform with { Vocabulary = 0, MissingCtcVocabulary = true } };
        }
        DecoderConfig? bound = spec.Decoder;
        if (network.SpeechEncoder is { Decoder: true } && files.Any(f => f.Name == "tokenizer.json") ||
            network.Family == PipelineFamily.Sequence && spec.Program.Tasks.Contains("text2text-generation"))
        {
            var source = spec.ResolvedConfig != null ? JsonSerializer.Deserialize<JsonElement>(spec.ResolvedConfig) : config;
            bound = DecoderConfig.FromCrossAttention(source, network, tensors);
        }
        network = await BindAudioProcessorAsync(bundle, network, spec.Program, config, policy, ct, bound?.CrossAttention == null);
        // Keep the worker's crop policy in lockstep with the plan, including overrides declared
        // in processor_config.json. A later stage may not receive the original processor file.
        if (network.Hybrid is { } path && path.Model != spec.Network.Hybrid?.Model)
            spec = spec.WithHybrid(path);
        if (network.GridPrompt is { } grid && grid != spec.Network.GridPrompt) spec = spec.WithGrid(grid);
        if (spec.ResolvedConfig is { } bytes)
        {
            int position = files.FindIndex(f => f.Name == "config.json");
            if (position < 0) throw new NotSupportedException(TensorProgram.Missing);
            files[position] = files[position] with
            {
                Content = bytes, Digest = Convert.ToHexStringLower(SHA256.HashData(bytes)), Bytes = bytes.Length
            };
            ValidateFiles(files, policy);
        }
        if (files.Any(f => f.Name is PairedSentencePiece.Source or PairedSentencePiece.Target or PairedSentencePiece.TargetVocabulary))
        {
            if (network.Family == PipelineFamily.Sequence && spec.Program.Tasks.Contains("text2text-generation"))
            {
                var source = spec.ResolvedConfig != null ? JsonSerializer.Deserialize<JsonElement>(spec.ResolvedConfig) : config;
                bundle = await BindPairedVocabularyAsync(bundle, files, source, policy, ct);
            }
            else files.RemoveAll(f => f.Name is PairedSentencePiece.Source or PairedSentencePiece.Target or PairedSentencePiece.TargetVocabulary);
        }
        if (network.Waveform == null && network.UsesTokenizer(new(0, network.Blocks)))
            bundle = await BindSentencePieceAsync(bundle, files, policy, ct);
        if (network.DualAttention != null && !files.Any(f => f.Name == "preprocessor_config.json"))
            throw new NotSupportedException(DualAttentionGeometry.MissingProcessor);
        bool vocabulary = HasVocabulary(files);
        if (!vocabulary)
        {
            if (network.DualAttention != null || network.Family is PipelineFamily.Encoder or PipelineFamily.Sequence or
                PipelineFamily.Blip || spec.Program.Implementation == "vilt")
                throw new NotSupportedException(TensorProgram.MissingTokenizer);
            if (network.Contrastive is { } visual)
            {
                spec = spec with { Program = spec.Program with { Tasks = [visual.FeatureTask] } };
                network = network.VisualFeatures();
                bundle = bundle with { Tag = visual.FeatureTask };
            }
            if (network.Windows is { Acoustic: true, WithText: true })
            {
                spec = spec with { Program = spec.Program with { Tasks = ["audio-feature-extraction"] } };
                network = network.ForSpeechTask("audio-feature-extraction");
            }
        }
        if ((network.DualAttention != null || network.PatchDetection != null || network.AxialImage != null ||
             network.Family is PipelineFamily.Residual or PipelineFamily.Detection or PipelineFamily.Pyramid) &&
            files.FirstOrDefault(f => f.Name == "preprocessor_config.json") is { } processor)
        {
            using var image = JsonDocument.Parse(await ReadFileAsync(Address(bundle, processor), policy.MaxMetadataBytes, ct));
            network = network.DualAttention is { } dual ? dual.WithProcessor(image.RootElement).Network() :
                network.AxialImage is { } axial ? axial.WithProcessor(image.RootElement).Network() :
                network.PatchDetection is { } shape
                ? (shape with { Resize = shape.Resize.WithProcessor(image.RootElement) }).Network()
                : network.WithResolution(image.RootElement);
        }
        if (network.Family == PipelineFamily.Vits && !files.Any(f => f.Name == "vocab.json" && f.Bytes > 0))
            throw new NotSupportedException(TensorProgram.MissingTokenizer);
        if (spec.Program.MaskRows > 0)
        {
            var program = await BindMaskAsync(bundle, spec.Program, config, files, policy, ct);
            spec = spec with { Program = program };
            if (bundle.Tag == "fill-mask" && !program.Supports(bundle.Tag))
                bundle = bundle with { Tag = program.Tasks[0] };
        }
        bool missingSpeechVocabulary = network switch
        {
            { SpeechEncoder.Decoder: true } => !vocabulary,
            { Acoustic.Decoder: true } => !files.Any(f => f.Name == "tokenizer.json" && f.Bytes > 0),
            { Zipformer.Vocabulary: > 0 } => !files.Any(f => f.Name == "tokens.json" && f.Bytes > 0),
            _ => false
        };
        if (missingSpeechVocabulary && spec.Program.Supports("automatic-speech-recognition"))
        {
            // The acoustic encoder and any supervised head do not need the decoder's vocabulary.
            var remaining = spec.Program.Tasks.Where(t => t != "automatic-speech-recognition").ToArray();
            if (remaining.Length == 0) throw new NotSupportedException(TensorProgram.MissingTokenizer);
            spec = spec with { Program = spec.Program with { Tasks = remaining } };
            bundle = bundle with { Tag = remaining.Contains(bundle.Tag) ? bundle.Tag : remaining[0] };
        }
        if (spec.Network.PackedRows != null) network = network with { PackedRows = spec.Network.PackedRows };
        var (decoder, sampling) = network.Hybrid != null || network.Gated != null ||
            bound != null || DecoderConfig.Supports(spec.Program.Implementation)
            ? await BindDecoderAsync(bundle, files, spec.ResolvedConfig ?? JsonSerializer.SerializeToUtf8Bytes(config),
                tensors, policy, ct, network.Gated?.TextConfig, network.Hybrid?.Model, bound)
            : (null, CodebookSampling.Greedy);
        if (decoder?.Config.Generation is { } rules && network.SpeechEncoder is { } speech)
        {
            var languages = SpeechLanguages.Tokens(rules.Languages, speech.Vocabulary)?.Keys.ToArray();
            network = network with { SpeechEncoder = speech with { Languages = languages } };
            // A variable control prefix must remain on the leader. An independent output head
            // cannot reconstruct that prefix for no-repeat filtering from hidden states alone.
            if (!decoder.Config.TieWordEmbeddings && decoder.Config.CrossAttention?.HistoryTokens > 0 &&
                (languages != null || decoder.Config.CrossAttention?.AutomaticPrefix != null))
                decoder = null;
        }
        long metadata = files.Where(f => !IsWeight(f)).Sum(f => f.Bytes);
        // Tensor prompts use the component worker's two-branch activation contract.
        if (!bundle.ComponentProgram && network.Denoising is { TextSections: true } tower)
            network = network with { Denoising = tower with { TextSections = false } };
        tensors = network.StageIndex(tensors);
        var layout = network.Measure(tensors, metadata, decoder?.Config);
        var verified = bundle with
        {
            Architecture = spec.Program.Implementation, Program = spec.Program, Network = layout.Network, Files = files, Decoder = decoder,
            Tag = string.IsNullOrWhiteSpace(bundle.Tag) ? spec.Program.Tasks[0] : bundle.Tag, Layout = layout, Index = tensors
        };
        if (network.Hybrid != null || network.GridPrompt != null)
            verified = verified with { Markers = await ReadMediaMarkersAsync(bundle, files, policy, ct) };
        if (network.Hybrid != null)
            verified = verified with { CodebookDecoder = verified.BindCodebookDecoder(tensors, sampling) };
        return verified.MeasurePaths(tensors, metadata);
    }

    // Called after normalizing SentencePiece. Mirror LocalVocabulary.Build's
    // precedence so a stray merges file cannot select a missing vocabulary.
    private static bool HasVocabulary(IReadOnlyCollection<PipelineFile> files)
    {
        if (files.FirstOrDefault(f => f.Name == "tokenizer.json") is { } tokenizer) return tokenizer.Bytes > 0;
        string vocabulary = files.Any(f => f.Name == "merges.txt") ? "vocab.json" : "vocab.txt";
        return files.Any(f => f.Name == vocabulary && f.Bytes > 0);
    }

    private async Task<PipelineNetwork> BindAudioProcessorAsync(PipelineBundle bundle, PipelineNetwork network,
        TensorProgram program, JsonElement config, HubReadPolicy policy, CancellationToken ct, bool readLanguages)
    {
        var files = bundle.Files;
        // These feature extractors read a root-level sampling_rate. Store it in the catalog
        // so request planning needs neither a Hub request nor the user's WAV header.
        int rate = network switch
        {
            { Windows.Acoustic: true } => WaveformBudget.PatchRate,
            { TemporalEmbedding: { } temporal } => temporal.SampleRate,
            { CodecEncoder: { } encoder } => encoder.SampleRate,
            { Family: PipelineFamily.AudioFeatures or PipelineFamily.SpeechEncoder } => WaveformBudget.SpeechRate,
            { Family: PipelineFamily.Vision } when program.Supports("audio-feature-extraction") => WaveformBudget.SpeechRate,
            _ => 0
        };
        if (rate > 0)
        {
            if (readLanguages && network.SpeechEncoder is { Decoder: true } decoder)
            {
                string[]? languages = null;
                if (files.FirstOrDefault(f => f.Name == "generation_config.json") is { } generation)
                {
                    using var settings = JsonDocument.Parse(generation.Content ??
                        await ReadFileAsync(Address(bundle, generation), policy.MaxMetadataBytes, ct));
                    languages = SpeechLanguages.Names(settings.RootElement, decoder.Vocabulary);
                }
                languages ??= SpeechLanguages.Names(config, decoder.Vocabulary);
                if (languages != null)
                    network = network with { SpeechEncoder = decoder with { Languages = languages } };
            }
            if (files.FirstOrDefault(f => f.Name == "preprocessor_config.json") is { } extractor)
            {
                using var sound = JsonDocument.Parse(await ReadFileAsync(Address(bundle, extractor), policy.MaxMetadataBytes, ct));
                rate = WaveformBudget.ReadRate(sound.RootElement, rate);
                if (network.Windows is { Acoustic: true } windows)
                    network = network with { Windows = windows.WithProcessor(sound.RootElement) };
                if (network.SpeechEncoder is { } speech)
                    network = network with { SpeechEncoder = speech.WithProcessor(sound.RootElement, network.Positions) };
                if (network.Waveform?.Conformer is { Channels: > 0 } mel)
                    network = network with { Hop = mel.Hop(sound.RootElement) };
                network.CodecEncoder?.ValidateProcessor(sound.RootElement);
                if (network.TemporalEmbedding is { } trained && trained.SampleRate != rate ||
                    network.CodecEncoder is { } shape && shape.SampleRate != rate)
                    throw new NotSupportedException(TensorProgram.Incomplete);
            }
            else if (network.Windows is { Acoustic: true } patches)
                network = network with { Windows = patches.WithProcessor(default) };
            else if (network.Waveform?.Conformer is { Channels: > 0 } fallback)
                network = network with { Hop = fallback.Hop(default) };
            return network with { SampleRate = rate };
        }
        if (network.Acoustic is { } acoustic)
        {
            var file = files.FirstOrDefault(f => f.Name == "preprocessor_config.json") ??
                files.FirstOrDefault(f => f.Name == "processor_config.json");
            if (file != null)
            {
                using var sound = JsonDocument.Parse(await ReadFileAsync(Address(bundle, file), policy.MaxMetadataBytes, ct));
                network = acoustic.WithProcessor(network, sound.RootElement);
            }
            return network;
        }
        if (network.Gated is { VisionConfig: { } vision } gated)
        {
            AxialProcessor processor = default;
            foreach (var name in AxialProcessor.Files)
            {
                if (files.FirstOrDefault(f => f.Name == name) is not { } settings) continue;
                using var media = JsonDocument.Parse(settings.Content ??
                    await ReadFileAsync(Address(bundle, settings), policy.MaxMetadataBytes, ct));
                processor = processor.Include(name, media.RootElement);
            }
            return network with { Gated = gated with { VisionConfig = processor.Apply(vision) } };
        }
        if (network.GridPrompt is { } grid)
        {
            foreach (var name in new[] { "preprocessor_config.json", "video_preprocessor_config.json", "processor_config.json" })
            {
                var part = files.FirstOrDefault(f => f.Name == name);
                if (part == null) continue;
                using var media = JsonDocument.Parse(part.Content ?? await ReadFileAsync(Address(bundle, part), policy.MaxMetadataBytes, ct));
                grid = grid.WithProcessor(media.RootElement, name);
            }
            return network with { GridPrompt = grid };
        }
        return network.Hybrid is { } path ? await BindHybridProcessorsAsync(bundle, path, policy, ct) : network;
    }

    internal static bool IsCheckpointSource(PipelineFile file) => RepositoryFiles.IsCheckpointSource(file);

    private async Task<(HubRevision? Decoder, CodebookSampling Sampling)> BindDecoderAsync(
        PipelineBundle bundle, List<PipelineFile> files, byte[] description,
        WeightSlice[] tensors, HubReadPolicy policy, CancellationToken ct, GatedTextGeometry? gated = null,
        HybridModel? hybrid = null, DecoderConfig? bound = null)
    {
        var decoder = bound ?? (hybrid != null ? DecoderConfig.FromHybrid(JsonSerializer.Deserialize<JsonElement>(description), tensors) :
            gated == null ? DecoderConfig.Parse(description) : DecoderConfig.FromGated(gated, tensors)).BindWeights(tensors);
        var tokenizer = files.SingleOrDefault(f => f.Name == "tokenizer.json");
        BytePairSource? pairs = null;
        long vocabularyBytes = tokenizer?.Bytes ?? 0;
        if (tokenizer == null)
            (pairs, vocabularyBytes) = await BindBytePairsAsync(bundle, files, decoder.VocabSize, policy.MaxMetadataBytes, ct);
        var sampling = CodebookSampling.Greedy;
        if (files.SingleOrDefault(f => f.Name == "generation_config.json") is { } generation)
        {
            var bytes = generation.Content ?? await ReadFileAsync(Address(bundle, generation), policy.MaxMetadataBytes, ct);
            decoder = decoder.WithGenerationSettings(bytes);
            if (hybrid?.Codes != null) sampling = CodebookSampling.Parse(bytes);
        }
        var sources = files.Where(f => IsWeight(f) && f.TensorPrefix == null).ToArray();
        bool sharded = sources.Length > 1;
        bool standard = sources.All(f => f.Name == f.Remote && SafeTensorArchive.IsShardName(f.Name)) &&
            (sharded ? files.Any(f => f.Name == "model.safetensors.index.json") :
                sources is [{ Name: "model.safetensors" }]);
        var revision = new HubRevision(bundle.Repository, bundle.Revision, sharded, decoder)
        {
            CompatibleTokenizer = tokenizer != null && tokenizer.Name != tokenizer.Remote,
            SentencePiece = bundle.SentencePiece,
            BytePairs = pairs,
            VocabularyBytes = vocabularyBytes,
            VocabularyDigest = tokenizer?.Digest ?? pairs?.Digest,
            ReadPolicy = policy,
            Sources = standard ? null : sources
        };
        return (revision, sampling);
    }
}
