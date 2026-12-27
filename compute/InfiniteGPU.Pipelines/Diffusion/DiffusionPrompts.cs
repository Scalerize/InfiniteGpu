using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Two classifier-free guidance branches through a shared, range-partitioned
/// T5 tower. Padding token IDs before lookup and padding final embeddings with zeros
/// are distinct model semantics, including across provider boundaries.</summary>
internal sealed record DiffusionPrompts(StageContext Stage, T5Configuration Config, int Target, int Width,
    int DenoiseBlock, bool Truncate, bool PadTokens, PromptProjection? Projection = null)
{
    internal sealed record Reference(Func<Tensor> Encode, ActivationLimit Limit, long[] Dimensions);

    internal Tensor[] Encode(Func<(string Prompt, string Negative)> prompts, Reference? reference = null)
    {
        using var scope = NewDisposeScope();
        var stage = Stage;
        var config = Config;
        int target = Target;
        if (target < 1 || config.Width != Width || config.NumLayers <= 0 ||
            DenoiseBlock != 1 && DenoiseBlock != checked(config.NumLayers + 1))
            throw new InvalidDataException("Incompatible text conditioning layers.");
        using var text = stage.Weights.Component("text_encoder");
        var pair = stage.First ? Embed(text, prompts(), reference) : Resume(reference);
        if (!Valid(pair[0]) || !Valid(pair[1]) || reference != null &&
            (pair[2].dtype != ScalarType.Float32 || !pair[2].shape.AsSpan().SequenceEqual(reference.Dimensions)))
            throw new InvalidDataException("Unexpected diffusion conditioning input.");
        bool Valid(Tensor x) => x.dtype == ScalarType.Float32 && x.shape is [1, > 0 and var rows, var width] &&
            (PadTokens ? rows == target : rows <= target) && width == config.Width;

        int first = Math.Max(0, stage.Start - 1);
        int end = DenoiseBlock == 1 ? config.NumLayers : Math.Min(config.NumLayers, stage.End - 1);
        bool complete = end == config.NumLayers;
        // Some UMT5 descriptions omit scalable_attention. The last active layer's
        // directory entry distinguishes local bias from a shared layer-zero table.
        if (end > 1)
            config = config with { ScalableAttention = text.Has($"encoder.block.{end - 1}.layer.0.SelfAttention.relative_attention_bias.weight") };
        if (Projection != null)
        {
            pair = ApplySection(text, config, pair, reference != null);
            complete &= Projection.Section is { Attention: false, Ends: true };
        }
        else if (stage.MultiBlockStage)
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
        // Unpadded text retains its actual length through every self-attention layer.
        var padded = zeros(2, target, config.Width);
        for (int branch = 0; branch < 2; branch++)
            padded.narrow(0, branch, 1).narrow(1, 0, pair[branch].size(1)).copy_(pair[branch]);
        return reference != null ? [padded.MoveToOuterDisposeScope(), pair[2].MoveToOuterDisposeScope()] : [padded.MoveToOuterDisposeScope()];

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

    private Tensor[] Embed(ModelWeights text, (string Prompt, string Negative) prompts, Reference? reference)
    {
        using var scope = NewDisposeScope();
        var stage = Stage;
        var config = Config;
        int target = Target;
        var branches = new Tensor[reference != null ? 3 : 2];
        using (var lookup = stage.MultiBlockStage ? text.Section(name =>
            name is "text_encoder.shared.weight" or "text_encoder.encoder.embed_tokens.weight") : null)
        using (var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory))
        {
            var encoder = new T5Transformer(stage with { Weights = lookup ?? text }, config);
            for (int i = 0; i < 2; i++)
            {
                string textInput = i == 1 ? prompts.Prompt : prompts.Negative;
                long[] ids = tokenizer.Ids(textInput, true);
                if (ids.Length == 0) ids = [config.EosTokenId];
                if (ids.Length > target)
                {
                    if (!Truncate) throw new InvalidDataException("Prompt exceeds DiffusionTextLength.");
                    ids = ids[..target];
                    ids[^1] = config.EosTokenId;
                }
                if (PadTokens && ids.Length < target)
                {
                    int start = ids.Length;
                    Array.Resize(ref ids, target);
                    Array.Fill(ids, (long)(config.PadTokenId ?? 0), start, target - start);
                }
                branches[i] = encoder.Embed(ids).MoveToOuterDisposeScope();
            }
        }
        if (reference != null) branches[2] = reference.Encode().MoveToOuterDisposeScope();
        return branches;
    }

    private Tensor[] ApplySection(ModelWeights text, T5Configuration config, Tensor[] pair, bool reference)
    {
        var proof = Projection!;
        var part = TensorSectionRunner.Validate(Stage, config.NumLayers, Width, Target, config.NumHeads, proof.Expansion);
        if (proof.Section != part || proof.Heads != config.NumHeads || proof.Width != Width || proof.HeadWidth <= 0 ||
            config.Expansion.HasValue && config.Expansion != proof.Expansion || config.SequenceClassifier != null)
            throw new InvalidDataException("Incompatible prompt projection geometry.");

        string prefix = $"encoder.block.{Stage.Start - 1}.layer.";
        var matrix = text.Describe(prefix + (part.Attention ? "0.SelfAttention.q.weight" : "1.DenseReluDense.wo.weight"));
        if (matrix.Dimensions.Length != 2 || (part.Attention
            ? matrix.Dimensions[0] != (long)part.Count * proof.HeadWidth : matrix.Dimensions[1] != part.Count))
            throw new InvalidDataException("The selected prompt projection differs from its weight interval.");

        var encoder = new T5Transformer(Stage with { Weights = text }, config);
        int fields = reference ? 3 : 2;
        var result = new Tensor[fields + (part.Ends ? 0 : 2)];
        if (reference) result[2] = pair[2];
        for (int i = 0; i < 2; ++i)
        {
            Stage.Cancellation.ThrowIfCancellationRequested();
            using var sum = part.Starts ? null : pair[fields + i];
            var update = encoder.ApplySection(part, pair[i], sum);
            if (part.Ends)
            {
                result[i] = update;
                pair[i].Dispose();
            }
            else
            {
                result[i] = pair[i];
                result[fields + i] = update;
            }
        }
        return result;
    }

    private Tensor[] Resume(Reference? reference)
    {
        using var input = new ActivationStream(Stage, false);
        var branch = ActivationLimit.Floats(3, Target, Width);
        ActivationLimit[] limits = reference == null ? [branch, branch] : [branch, branch, reference.Limit];
        if (Projection?.Section.Starts == false) limits = [.. limits, branch, branch];
        var pair = input.ReadBounded(limits);
        input.ExpectEnd();
        return pair;
    }
}
