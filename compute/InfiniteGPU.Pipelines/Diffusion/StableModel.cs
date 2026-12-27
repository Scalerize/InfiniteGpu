using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class StableModel(StageContext stage, RenderSize size) : IDiffusionModel
{
    private readonly StableVaeConfig _vae = Configuration.Read<StableVaeConfig>(stage.Model, "vae.config.json");
    private readonly UnetConfig _unet = Configuration.Read<UnetConfig>(stage.Model, "unet.config.json");
    private bool Video => stage.Task == "image-to-video";
    private bool TextOnly => stage.Task is "text-to-image" or "text-to-video";
    private int Height => size.Height / _vae.SpatialScale;
    private int Width => size.Width / _vae.SpatialScale;
    private long[] LatentShape => [size.Frames, _vae.LatentChannels, Height, Width];

    public Tensor[] Resume(ActivationStream input, bool predict)
    {
        ActivationLimit Frame(int count) =>
            ActivationLimit.Floats(4, checked((long)count * Height * Width), _vae.LatentChannels);
        if (!predict) return input.ReadBounded(Frame(size.Frames));
        var text = Video ? null : Configuration.ReadOrDefault<ClipTower>(stage.Model, "text_encoder.config.json");
        int tokens = text?.MaxPositionEmbeddings ?? 1;
        int width = _unet.PromptWidth > 0 ? _unet.PromptWidth : text?.HiddenSize ?? 0;
        var condition = ActivationLimit.Floats(3, 2L * tokens, width);
        var data = TextOnly ? input.ReadBounded(condition) : input.ReadBounded(condition, Frame(1));
        if (!data[0].shape.AsSpan().SequenceEqual([2L, tokens, width]))
            throw new InvalidDataException("Mismatched conditioning sequence.");
        return data;
    }

    private Tensor Tower(ModelWeights weights, ClipTower config, string root, Tensor hidden, bool causal)
    {
        using var scope = NewDisposeScope();
        var blocks = new ClipBlocks(weights, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        var x = hidden.alias();
        for (int i = 0; i < config.NumHiddenLayers; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = blocks.Layer(x, $"{root}.encoder.layers.{i}", config, causal);
            x.Dispose();
            x = next;
        }
        return x.MoveToOuterDisposeScope();
    }

    private Tensor EncodeText()
    {
        using var scope = NewDisposeScope();
        using var weights = stage.Weights.Component("text_encoder");
        var config = Configuration.Read<ClipTower>(stage.Model, "text_encoder.config.json");
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        long[] emptyIds = tokenizer.Ids("", true), positive = tokenizer.Ids(stage.Text("prompt"), true);
        int limit = config.MaxPositionEmbeddings;
        if (emptyIds.Length == 0 || positive.Length > limit || emptyIds.Length > limit)
            throw new InvalidDataException("Prompt exceeds the CLIP context.");
        long[] ids = new long[checked(limit * 2)];
        Array.Fill(ids, emptyIds[^1]);
        emptyIds.CopyTo(ids, 0);
        positive.CopyTo(ids, limit);
        var x = weights.Lookup("text_model.embeddings.token_embedding", ids).view(2, limit, -1);
        weights.AddPositionsInPlace(x, "text_model.embeddings.position_embedding.weight");
        var state = Tower(weights, config, "text_model", x, true);
        return weights.Norm(state, "text_model.final_layer_norm", config.LayerNormEps).MoveToOuterDisposeScope();
    }

    private Tensor EncodeImage()
    {
        using var scope = NewDisposeScope();
        using var weights = stage.Weights.Component("image_encoder");
        var config = Configuration.Read<ClipTower>(stage.Model, "image_encoder.config.json");
        var processor = new ImageProcessor(stage);
        var input = processor.Load(config.ImageSize);
        var tokens = new ClipBlocks(weights).Patches(input, "vision_model.", config);
        var hidden = Tower(weights, config, "vision_model", tokens, false);
        var cls = weights.Norm(hidden.select(1, 0), "vision_model.post_layernorm", config.LayerNormEps);
        var embedding = weights.Linear(cls, "visual_projection").unsqueeze(1);
        return cat([zeros_like(embedding), embedding]).MoveToOuterDisposeScope();
    }

    public Tensor[] Condition()
    {
        using var scope = NewDisposeScope();
        var prompt = Video ? EncodeImage() : EncodeText();
        if (TextOnly) return [prompt.MoveToOuterDisposeScope()];
        var frame = new ImageProcessor(stage, new()).Load(size.Width, targetHeight: size.Height);
        ulong seed = (ulong)(stage.Limits.DiffusionSeed ?? Random.Shared.NextInt64());
        using var random = new Generator(seed + 1, CPU);
        if (Video) frame.add_(randn(frame.shape, generator: random) * stage.Limits.DiffusionVideoNoise);
        using var autoencoder = stage.Weights.Component("vae");
        var vae = new StableAutoencoder(autoencoder, _vae, 1, stage.Cancellation);
        var (mean, logVariance) = vae.Encode(frame);
        var latent = Video ? mean : _vae.ScalingFactor *
            (mean + (logVariance * .5).exp() * randn(mean.shape, generator: random) - (_vae.ShiftFactor ?? 0));
        return [prompt.MoveToOuterDisposeScope(), latent.MoveToOuterDisposeScope()];
    }

    public Tensor Denoise(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        using var weights = stage.Weights.Component("unet");
        var scheduler = Configuration.Read<NoiseSchedule>(stage.Model, "scheduler_config.json");
        if (size.Height % _vae.SpatialScale != 0 || size.Width % _vae.SpatialScale != 0 ||
            conditioning[0].dim() != 3 || conditioning[0].size(0) != 2 || _unet.OutChannels != _vae.LatentChannels ||
            conditioning.Length == 2 && !conditioning[1].shape.SequenceEqual([1L, _vae.LatentChannels, Height, Width]))
            throw new InvalidDataException("Invalid Stable Diffusion conditioning.");
        if (stage.Task == "text-to-video")
            return DenoiseTemporal(weights, scheduler, conditioning[0], generator).MoveToOuterDisposeScope();
        var model = new StableUnet(weights, _unet, size.Frames, stage.Cancellation);
        var prompt = conditioning[0].repeat_interleave(size.Frames, 0);
        var noise = randn(LatentShape, generator: generator);
        Tensor? image = conditioning.Length == 2 ? conditioning[1] : null;
        Tensor? extra = null, timeIds = null;
        if (Video)
        {
            var frame = image ?? throw new InvalidDataException("Missing image.");
            extra = cat([zeros_like(frame), frame]).repeat_interleave(size.Frames, 0);
            timeIds = tensor(new float[] { stage.Limits.DiffusionFramesPerSecond - 1, stage.Limits.DiffusionMotionBucket,
                (float)stage.Limits.DiffusionVideoNoise });
        }
        var guidance = Video ? linspace(1, stage.Limits.DiffusionGuidance, size.Frames).reshape(-1, 1, 1, 1) :
            tensor((float)stage.Limits.DiffusionGuidance);
        var result = scheduler.Solve(noise, Video ? null : image, stage.Limits.DiffusionImageStrength,
            stage.Limits.DiffusionSteps, (sample, t) =>
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var step = NewDisposeScope();
                var input = cat([sample, sample]);
                if (extra is not null) input = cat([input, extra], 1);
                var pair = model.Predict(input, t, prompt, timeIds).chunk(2);
                return (pair[0] + (pair[1] - pair[0]) * guidance).MoveToOuterDisposeScope();
            });
        return result.MoveToOuterDisposeScope();
    }

    public Tensor Decode(Tensor latents)
    {
        if (!latents.shape.SequenceEqual(LatentShape)) throw new InvalidDataException("Invalid Stable Diffusion latents.");
        using var weights = stage.Weights.Component("vae");
        if (!_unet.Temporal || size.Frames == 1)
            return new StableAutoencoder(weights, _vae, size.Frames, stage.Cancellation, stage.Limits.PrefillChunkTokens).Decode(latents);
        // Only a spatial VAE has independent frames. Temporal decoders retain their volume.
        using var scope = NewDisposeScope();
        var decoder = new StableAutoencoder(weights, _vae, 1, stage.Cancellation, stage.Limits.PrefillChunkTokens);
        var video = empty(new long[] { 1, 3, size.Frames, size.Height, size.Width });
        for (int i = 0; i < size.Frames; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var frame = NewDisposeScope();
            video.narrow(2, i, 1).copy_(decoder.Decode(latents.narrow(0, i, 1)));
        }
        return video.MoveToOuterDisposeScope();
    }
}
