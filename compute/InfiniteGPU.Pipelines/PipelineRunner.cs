using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines;

/// <summary>One offline lease per sandbox process. Only the provider may resolve Hub or artifact URLs.</summary>
public static class PipelineRunner
{
    private sealed record SpatialGenerationConfig(SpatialGeneration Spatial);

    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static Task<int> ServeAsync(CancellationToken ct) => ServeAsync(ct, null);

    internal static async Task<int> ServeAsync(CancellationToken ct, ProjectionFactory? projections)
    {
        PipelineReply result;
        try
        {
            var line = await Console.In.ReadLineAsync(ct) ?? throw new EndOfStreamException();
            var request = JsonSerializer.Deserialize<PipelineRequest>(line, Protocol)
                ?? throw new InvalidDataException("Missing request.");
            await using var guidance = request.Parameters.GuidanceSeat == null ? null :
                new GuidancePipe(Console.OpenStandardInput(), Console.OpenStandardOutput());
            result = Run(Environment.CurrentDirectory, request, ct, guidance, projections);
        }
        catch (Exception e)
        {
            // Stable codes only. Native errors can contain private text and host paths.
            result = new(false, Error: e switch
            {
                GuidanceTransportException => "guidance_transport_unavailable",
                NotSupportedException => "unsupported_model",
                OutOfMemoryException => "memory_budget",
                System.Runtime.InteropServices.ExternalException native when
                    native.Message.Contains("allocate memory", StringComparison.OrdinalIgnoreCase) ||
                    native.Message.Contains("out of memory", StringComparison.OrdinalIgnoreCase) => "memory_budget",
                InvalidDataException or ArgumentException or JsonException or OverflowException => "invalid_pipeline_input",
                IOException => "pipeline_io",
                _ => "pipeline_inference"
            });
        }
        await Console.OpenStandardOutput().WriteAsync(JsonSerializer.SerializeToUtf8Bytes(result, Protocol), ct);
        return result.Ok ? 0 : 1;
    }

    public static PipelineReply Run(string directory, PipelineRequest request, CancellationToken ct = default) =>
        Run(directory, request, ct, null);

    private static PipelineReply Run(string directory, PipelineRequest request, CancellationToken ct,
        IMessageChannel? guidance, ProjectionFactory? projections = null)
    {
        var parameters = request.Parameters;
        var limits = parameters.Pipeline.Limits ?? new PipelineRuntimeLimits();
        Validator.ValidateObject(limits, new ValidationContext(limits), true);
        if (parameters.Assembly != null && (guidance != null || parameters.GuidanceSeat != null))
            throw new InvalidDataException("A guidance pair cannot assemble a passage.");
        if (parameters.Assembly is { } parts)
        {
            if (parameters.Pipeline.Pipeline != "text-to-audio") throw new InvalidDataException("Invalid audio assembly.");
            var start = Stopwatch.GetTimestamp();
            var joined = PassageAssembly.Join(directory, parts, limits, ct);
            return joined with { Seconds = Stopwatch.GetElapsedTime(start).TotalSeconds };
        }
        var model = Path.Combine(directory, "model");
        return RunModel(directory, model, parameters, limits, request.Threads, ct, guidance: guidance,
            adapter: request.Projection, projections: projections);
    }

    internal static PipelineReply RunModel(string directory, string model, PipelineParameters parameters,
        PipelineRuntimeLimits limits, int threads, CancellationToken ct, SafeTensorArchive? archive = null,
        IMessageChannel? guidance = null, ProjectionAdapter? adapter = null, ProjectionFactory? projections = null)
    {
        ct.ThrowIfCancellationRequested();
        var start = Stopwatch.GetTimestamp();
        set_num_threads(Math.Clamp(threads, 1, Environment.ProcessorCount));
        using var inference = inference_mode();
        using var scope = NewDisposeScope();
        archive ??= new SafeTensorArchive(model, limits.MaxHeaderMiB << 20, limits.MaxHubFiles);
        PipelineStage? assignment = null;
        if (parameters.Partition is { } partition)
        {
            if (partition.Stages == null || (uint)partition.Index >= partition.Stages.Length ||
                partition.Stages[partition.Index] == null)
                throw new InvalidDataException("Invalid pipeline stage index.");
            if (parameters.GuidanceSeat != null || partition.Stages.Any(s => s?.Tensor != null || s?.Guidance != null))
                partition.ValidateStages();
            assignment = partition.Stages[partition.Index];
        }
        long reserved = assignment?.MatrixWorkspaceBytes ?? parameters.MatrixWorkspaceBytes;
        long streamFrom = assignment?.StreamFromBytes ?? parameters.StreamFromBytes;
        if (reserved < 0 || reserved > (long)limits.MatrixWorkspaceMiB << 20 || streamFrom < 0 ||
            streamFrom > 0 && reserved != 0)
            throw new InvalidDataException("Invalid matrix workspace.");
        // The native projection cache and CPU matrix optimizer cannot spend the same workspace twice.
        // Use dimensions from the header only. Streaming and quantized readers keep their own budgets.
        int width = adapter == null || projections == null || reserved <= 0 || streamFrom != 0 ? 0 :
            (int)archive.Tensors.Where(s => s.DType is "F32" or "F16" or "BF16" &&
                s.Dimensions is [>= 128 and <= 65536, >= 128 and <= 65536] &&
                s.Name.EndsWith(".weight", StringComparison.Ordinal))
                .Select(s => Math.Min(s.Dimensions[0], s.Dimensions[1])).DefaultIfEmpty().Max();
        long probeStart = Stopwatch.GetTimestamp();
        using var projection = width > 0 ? projections!(adapter!, reserved, width, ct) : null;
        long probeTime = Stopwatch.GetTimestamp() - probeStart;
        using var matrix = projection == null && reserved > 0 && limits.MatrixRelativeTolerance > 0 ?
            new AdaptiveMatrix(reserved, limits.MatrixRelativeTolerance) : null;
        var packed = ReadProjections(model, archive);
        using var weights = new ModelWeights(archive, ct, matrix: matrix, streamFromBytes: streamFrom,
            compressed: packed, extendedStreaming: parameters.Pipeline.ExtendedStreaming)
            { Projection = projection?.Device };
        var stage = new StageContext(directory, model, weights, parameters, limits, ct);
        var exchange = GuidanceExchange.Bind(stage, guidance);
        if (exchange != null)
        {
            if (!File.Exists(Path.Combine(model, "model_index.json")))
                throw new InvalidDataException("A guidance pair requires a diffusion graph.");
            stage = stage with { Guidance = exchange };
        }
        if (File.Exists(Path.Combine(model, "model_index.json")))
            return Finish(DiffusionRun.Execute(stage));
        if (assignment?.Tensor != null)
            return Finish(RunSection(stage));
        var architecture = Configuration.Read<ModelType>(model).ModelTypeName;
        var reply = (architecture, stage.Task) switch
        {
            (_, "text-generation") when DecoderConfig.Supports(architecture) => DenseGenerator.Text(stage, DecoderConfig.Read(model, limits.MaxMetadataMiB << 20)),
            (ImageLayers.Implementation, "image-classification" or "image-feature-extraction") =>
                new ImageLayerRunner(stage, Configuration.Read<ImageLayerRunner.Config>(model)).Run(),
            (GridPrompt.Implementation, "image-text-to-text" or "video-text-to-text" or "text-generation") =>
                new GridInference(stage, Configuration.Read<GridInference.Config>(model)).Run(),
            (HybridModel.Implementation, _) => new HybridInference(stage,
                Configuration.Read<HybridInference.Config>(model).Hybrid.ForTask(stage.Task, parameters.Pipeline.MaxNewTokens)).Run(),
            (SpatialGeneration.Implementation, "image-to-3d") =>
                new SpatialGenerationModel(stage, Configuration.Read<SpatialGenerationConfig>(model).Spatial).Run(),
            (TriplaneConfiguration.Implementation, "image-to-3d") =>
                new TriplaneModel(stage, Configuration.Read<TriplaneModel.Config>(model).TriplaneField).Run(),
            (GatedDecoderGeometry.Implementation, "image-text-to-text" or "video-text-to-text" or "text-generation") =>
                new GatedVisionLanguage(stage, Configuration.Read<GatedDecoderGeometry>(model).ForTask(stage.Task)).Run(),
            (DualAttentionGeometry.Implementation, "image-text-to-text" or "image-to-text") =>
                new DualAttentionModel(stage, Configuration.Read<DualAttentionConfiguration>(model)).Run(),
            ("blip", "visual-question-answering" or "image-text-to-text") =>
                new BlipModel(stage, Configuration.Read<BlipConfiguration>(model)).Run(),
            ("idefics3" or "smolvlm", "image-text-to-text" or "video-text-to-text") =>
                new VisualLanguageModel(stage, Configuration.Read<VisualLanguageConfiguration>(model)).Run(),
            ("clip" or "xclip" or "siglip", _) => new ClipModel(stage, Configuration.Read<ClipConfiguration>(model)).Run(),
            ("swin", "image-classification" or "image-feature-extraction") =>
                new WindowClassifier(stage, Configuration.Read<WindowConfiguration>(model)).Run(),
            ("segformer", "image-segmentation" or "image-classification" or "image-feature-extraction") =>
                new PyramidEncoder(stage, Configuration.Read<PyramidConfiguration>(model)).Run(),
            ("depth_anything", "depth-estimation") =>
                new DepthEstimator(stage, Configuration.Read<DepthConfiguration>(model)).Run(),
            ("detr", "object-detection") =>
                new DetectionModel(stage, Configuration.Read<DetectionConfiguration>(model)).Run(),
            ("yolos", "object-detection") =>
                new PatchDetector(stage, Configuration.Read<PatchDetectionConfiguration>(model)).Run(),
            ("resnet", "image-classification" or "image-feature-extraction") =>
                new ResidualModel(stage, Configuration.Read<ResidualConfiguration>(model)).Run(),
            (DepthwiseImageGeometry.Implementation, "image-classification" or "image-feature-extraction") =>
                new DepthwiseImageEncoder(stage, Configuration.Read<DepthwiseImageConfiguration>(model)).Run(),
            (MobileImageGeometry.Implementation, "image-classification" or "image-feature-extraction" or "image-segmentation") =>
                new MobileImageEncoder(stage, Configuration.Read<MobileImageConfiguration>(model)).Run(),
            (RecurrentVideoGeometry.Implementation, "video-classification" or "video-feature-extraction") =>
                new RecurrentVideoModel(stage, Configuration.Read<RecurrentVideoConfiguration>(model)).Run(),
            (AxialImageGeometry.Implementation or AxialImageGeometry.Learned, "image-classification" or "image-feature-extraction") =>
                new AxialImageEncoder(stage, Configuration.Read<AxialImageConfiguration>(model)).Run(),
            ("vit" or "vilt" or "deit" or "videomae" or "vivit" or "timesformer" or "beit" or VideoAttentionGrid.Implementation, _) =>
                new VisionTransformer(stage, Configuration.Read<VisionConfiguration>(model)).Run(),
            ("bert" or "roberta" or "xlm-roberta" or "camembert" or "distilbert" or "electra" or
                "mpnet" or "layoutlm", _) => new EncoderModel(stage, Configuration.Read<EncoderConfiguration>(model)).Run(),
            ("t5" or "mt5" or "umt5", "text2text-generation" or "feature-extraction" or "sentence-similarity") => new SequenceGeneration(stage,
                new T5Transformer(stage, Configuration.Read<T5Configuration>(model))).Run(),
            (SequenceClassifierGeometry.Implementation, "text-classification" or "zero-shot-classification") =>
                new SequenceClassification(stage, Configuration.Read<SequenceConfiguration>(model)).Run(),
            ("bart" or "mbart" or "marian" or "pegasus", "text2text-generation") => new SequenceGeneration(stage,
                new SequenceTransformer(stage, Configuration.Read<SequenceConfiguration>(model))).Run(),
            ("clap", "zero-shot-audio-classification" or "audio-feature-extraction" or "feature-extraction") =>
                new AudioTextModel(stage, Configuration.Read<AudioTextConfiguration>(model)).Run(),
            (CodecEncoderGeometry.Implementation, "audio-feature-extraction") =>
                new CodecEncoder(stage, Configuration.Read<CodecConfiguration>(model).WaveformCodec).Run(),
            (TemporalEmbeddingGeometry.Implementation, "audio-feature-extraction") =>
                new TemporalEmbeddingModel(stage, Configuration.Read<TemporalEmbeddingConfiguration>(model)).Run(),
            ("zipformer" or "zapformer", "automatic-speech-recognition" or "audio-feature-extraction") =>
                new ZipformerModel(stage, Configuration.Read<ZipformerConfiguration>(model)).Run(),
            ("parakeet_tdt" or "parakeet_rnnt" or "parakeet_ctc" or "parakeet_encoder",
                "automatic-speech-recognition" or "audio-feature-extraction") =>
                new ConformerModel(stage, Configuration.Read<TransducerConfiguration>(model)).Run(),
            ("wav2vec2" or "hubert" or "wavlm", "automatic-speech-recognition" or "audio-classification" or "audio-feature-extraction") =>
                new WaveformEncoder(stage, Configuration.Read<WaveformConfiguration>(model)).Run(),
            ("audio-spectrogram-transformer", "audio-classification" or "audio-feature-extraction") =>
                new SpectrogramTransformer(stage, Configuration.Read<VisionConfiguration>(model)).Run(),
            ("whisper", "automatic-speech-recognition" or "audio-classification" or "audio-feature-extraction") =>
                new WhisperModel(stage, Configuration.Read<SequenceConfiguration>(model)).Run(),
            ("vits", "text-to-audio") => new VitsModel(stage, Configuration.Read<VitsConfiguration>(model)).Run(),
            _ => throw new NotSupportedException($"Unsupported pipeline {stage.Task} for {architecture}.")
        };
        if (stage.FrameEnds != null)
            reply = reply with { Windows = ActivationStream.Split(stage) };
        return Finish(reply);

        PipelineReply Finish(PipelineReply response) => response with
        {
            Seconds = Stopwatch.GetElapsedTime(start + probeTime).TotalSeconds,
            Accelerator = projection?.Usage
        };
    }

    internal static BlockMatrixIndex? ReadProjections(string model, SafeTensorArchive archive)
    {
        if (!archive.Tensors.Any(BlockMatrixIndex.NeedsConfiguration)) return null;
        if (!File.Exists(Path.Combine(model, "model_index.json")))
        {
            using var config = Configuration.Read<JsonDocument>(model);
            return new BlockMatrixIndex(archive.Tensors, config.RootElement);
        }
        JsonElement Read(string name)
        {
            using var config = Configuration.Read<JsonDocument>(model, name);
            return config.RootElement.Clone();
        }
        var index = Read("model_index.json");
        var description = DiffusionArchitecture.WithProjectionStorage(index, Read("transformer.config.json"),
            DiffusionArchitecture.Boundary(index) == null ? null : Read("transformer_2.config.json"));
        return new BlockMatrixIndex(archive.Tensors, description);
    }

    private static PipelineReply RunSection(StageContext stage)
    {
        string model = stage.Model;
        var architecture = Configuration.Read<ModelType>(model).ModelTypeName;
        return architecture switch
        {
            "bert" or "roberta" or "xlm-roberta" or "camembert" or "distilbert" or "electra" or
                "mpnet" or "layoutlm" => new EncoderModel(stage, Configuration.Read<EncoderConfiguration>(model)).RunSection(),
            "t5" or "mt5" or "umt5" => new T5Transformer(stage, Configuration.Read<T5Configuration>(model)).RunSection(),
            SequenceClassifierGeometry.Implementation when stage.Task is "text-classification" or "zero-shot-classification" =>
                new SequenceClassification(stage, Configuration.Read<SequenceConfiguration>(model)).Run(),
            "bart" or "mbart" or "marian" or "pegasus" or "whisper" => Sequence(),
            "clip" or "xclip" or "siglip" => new ClipModel(stage, Configuration.Read<ClipConfiguration>(model)).RunSection(),
            AxialImageGeometry.Implementation or AxialImageGeometry.Learned =>
                new AxialImageEncoder(stage, Configuration.Read<AxialImageConfiguration>(model)).Run(),
            "depth_anything" => new DepthEstimator(stage, Configuration.Read<DepthConfiguration>(model)).Run(),
            "vit" or "deit" or "beit" or "vilt" or "audio-spectrogram-transformer" or
                "videomae" or "vivit" or "timesformer" => Vision(),
            "wav2vec2" or "hubert" or "wavlm" =>
                new WaveformEncoder(stage, Configuration.Read<WaveformConfiguration>(model)).RunSection(),
            _ => throw new InvalidDataException("This pipeline has no independent tensor section.")
        };

        PipelineReply Sequence()
        {
            var config = Configuration.Read<SequenceConfiguration>(model);
            if (config.SpeechEncoder is { } speech) config = config with { Prefix = speech.Prefix };
            return new SequenceTransformer(stage, config).RunSection();
        }

        PipelineReply Vision()
        {
            var config = Configuration.Read<VisionConfiguration>(model);
            return new VisionTransformer(stage, config, config.SpectrogramPrefix).RunSection();
        }
    }

    private sealed record ModelType([property: JsonPropertyName("model_type")] string ModelTypeName);
}
