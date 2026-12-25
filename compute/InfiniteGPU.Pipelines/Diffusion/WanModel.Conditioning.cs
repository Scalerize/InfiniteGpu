using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanModel
{
    public Tensor[] Condition()
    {
        using var scope = NewDisposeScope();
        var config = _text ?? throw new InvalidDataException("Missing diffusion text configuration.");
        int target = stage.Limits.DiffusionTextLength;
        if (config.Width != _dit.TextDim || config.NumLayers <= 0 ||
            DenoiseBlock != 1 && DenoiseBlock != checked(config.NumLayers + 1))
            throw new InvalidDataException("Incompatible text conditioning layers.");
        bool image = stage.Task == "image-to-video";
        using var text = stage.Weights.Component("text_encoder");
        var pair = stage.First ? Embed(text, config, target) : ResumeText(image);
        if (!Valid(pair[0]) || !Valid(pair[1]) || image && (pair[2].dtype != ScalarType.Float32 ||
            !pair[2].shape.AsSpan().SequenceEqual([1L, _vae.ZDim, 1, Height, Width])))
            throw new InvalidDataException("Unexpected diffusion conditioning input.");
        bool Valid(Tensor x) => x.dtype == ScalarType.Float32 && x.shape is [1, > 0 and var rows, var width] &&
            rows <= target && width == config.Width;

        int first = Math.Max(0, stage.Start - 1);
        int end = DenoiseBlock == 1 ? config.NumLayers : Math.Min(config.NumLayers, stage.End - 1);
        bool complete = end == config.NumLayers;
        // Some UMT5 descriptions omit scalable_attention. The last active layer's
        // directory entry distinguishes local bias from a shared layer-zero table.
        if (end > 1)
            config = config with { ScalableAttention = text.Has($"encoder.block.{end - 1}.layer.0.SelfAttention.relative_attention_bias.weight") };
        if (stage.MultiBlockStage)
        {
            for (int i = first; i < end; i++)
            {
                using var layer = text.Section(name =>
                    DenoisingStack.IsTextBlock(name, i + 1, config.NumLayers, !config.ScalableAttention));
                Transform(layer, new(i, 1), i == config.NumLayers - 1);
            }
        }
        else if (first < end) Transform(text, new(first, end - first), complete);

        if (!complete) return pair.Select(t => t.MoveToOuterDisposeScope()).ToArray();
        // Keep both lengths intact across cuts. Zero padding before a self-attention
        // layer would change its softmax denominator.
        var padded = zeros(2, target, config.Width);
        for (int branch = 0; branch < 2; branch++)
            padded.narrow(0, branch, 1).narrow(1, 0, pair[branch].size(1)).copy_(pair[branch]);
        return image ? [padded.MoveToOuterDisposeScope(), pair[2].MoveToOuterDisposeScope()] : [padded.MoveToOuterDisposeScope()];

        void Transform(ModelWeights selected, LayerRange layers, bool normalize)
        {
            var encoder = new T5Transformer(stage with { Weights = selected }, config);
            for (int branch = 0; branch < 2; branch++)
            {
                var old = pair[branch];
                pair[branch] = encoder.Encode(old, layers, normalize);
                old.Dispose();
            }
        }
    }

    private Tensor[] Embed(ModelWeights text, T5Configuration config, int target)
    {
        using var scope = NewDisposeScope();
        var branches = new Tensor[stage.Task == "image-to-video" ? 3 : 2];
        using (var lookup = stage.MultiBlockStage ? text.Section(name =>
            name is "text_encoder.shared.weight" or "text_encoder.encoder.embed_tokens.weight") : null)
        using (var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory))
        {
            var encoder = new T5Transformer(stage with { Weights = lookup ?? text }, config);
            string prompt = stage.Parameters.Inputs.ContainsKey("prompt") ? stage.Text("prompt").Trim() : "";
            for (int i = 0; i < 2; i++)
            {
                long[] ids = tokenizer.Ids(i == 1 ? prompt : "", true);
                if (ids.Length == 0) ids = [config.EosTokenId];
                if (ids.Length > target) throw new InvalidDataException("Prompt exceeds DiffusionTextLength.");
                branches[i] = encoder.Embed(ids).MoveToOuterDisposeScope();
            }
        }
        if (branches.Length == 2) return branches;
        var frame = new ImageProcessor(stage, new()).Load(size.Width, targetHeight: size.Height);
        using var autoencoder = stage.Weights.Component("vae", stage.MultiBlockStage);
        int patch = _vae.PatchSize ?? 1;
        var shape = autoencoder.Describe("encoder.conv_in.weight").Dimensions;
        int channels = checked((int)Math.Max(shape[0], shape[1]));
        int rows = VolumeSlab.ConditioningTile(size.Height / patch, size.Width / patch, channels,
            (long)Height * Width, stage.Limits.PrefillChunkTokens);
        branches[2] = new WanAutoencoder(autoencoder, _vae, stage.Cancellation, rows)
            .Encode(frame.unsqueeze(2)).MoveToOuterDisposeScope();
        return branches;
    }

    private ActivationLimit Latent(int frames) =>
        ActivationLimit.Floats(5, checked((long)frames * Height * Width), _vae.ZDim);

    public Tensor[] Resume(ActivationStream input, bool predict)
    {
        if (!predict)
        {
            var shape = DecoderInput;
            return input.ReadBounded(ActivationLimit.Floats(5, checked(shape[2] * shape[3] * shape[4]), shape[1]));
        }
        var prompt = ActivationLimit.Floats(3, 2L * stage.Limits.DiffusionTextLength, _dit.TextDim);
        return stage.Task == "image-to-video" ? input.ReadBounded(prompt, Latent(1)) : input.ReadBounded(prompt);
    }

    private Tensor[] ResumeText(bool image)
    {
        using var input = new ActivationStream(stage, false);
        var branch = ActivationLimit.Floats(3, stage.Limits.DiffusionTextLength, _dit.TextDim);
        var pair = image ? input.ReadBounded(branch, branch, Latent(1)) : input.ReadBounded(branch, branch);
        input.ExpectEnd();
        return pair;
    }
}
