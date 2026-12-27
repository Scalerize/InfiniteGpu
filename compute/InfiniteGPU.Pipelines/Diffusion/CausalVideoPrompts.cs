using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Keep only the real text rows through the causal tower and the refiner.
/// The template is part of the causal context and is cropped after the last requested layer.</summary>
internal sealed class CausalVideoPrompts(StageContext stage, CausalPromptSettings config, PooledPromptSettings clip) : IDualStreamPrompts
{
    // Diffusers HunyuanVideoPipeline.DEFAULT_PROMPT_TEMPLATE (Apache-2.0, Licenses/Diffusers.txt).
    private const string Template = "<|start_header_id|>system<|end_header_id|>\n\nDescribe the video by detailing the following aspects: 1. The main content and theme of the video.2. The color, shape, size, texture, quantity, text, and spatial relationships of the objects.3. Actions, events, behaviors temporal relationships, physical movement changes of the objects.4. background environment, light, style and atmosphere.5. camera angles, movements, and transitions used in the video:<|eot_id|><|start_header_id|>user<|end_header_id|>\n\n{}<|eot_id|>";
    private const int Prefix = DualStreamVideo.TemplateLength;
    private int Maximum => Math.Min(DualStreamVideo.MaximumPrompt, stage.Limits.DiffusionTextLength);
    public int Layers => config.NumHiddenLayers - DualStreamVideo.SkipLayers;

    public Tensor[] Read(ActivationStream input, bool complete)
    {
        int length = Maximum + (complete ? 0 : Prefix);
        var pair = input.ReadBounded(ActivationLimit.Floats(3, length, config.HiddenSize),
            ActivationLimit.Floats(2, 1, clip.HiddenSize));
        Validate(pair, complete);
        return pair;
    }

    public void Validate(Tensor[] pair, bool complete)
    {
        int prefix = complete ? 0 : Prefix;
        if (pair.Length != 2 || pair[0].dtype != ScalarType.Float32 ||
            pair[0].shape is not [1, var length, var width] || length <= prefix ||
            length > Maximum + prefix || width != config.HiddenSize ||
            pair[1].dtype != ScalarType.Float32 || !pair[1].shape.AsSpan().SequenceEqual([1L, clip.HiddenSize]))
            throw new InvalidDataException("Invalid causal and pooled text activations.");
    }

    public Tensor[] Encode()
    {
        using var scope = NewDisposeScope();
        using var text = stage.Weights.Component("text_encoder");
        Tensor[] pair;
        if (stage.First)
        {
            string prompt = stage.Parameters.Inputs.ContainsKey("prompt") ? stage.Text("prompt") : "";
            using var embedding = text.Section("text_encoder.embed_tokens.");
            long[] ids = Tokenize(Template.Replace("{}", prompt, StringComparison.Ordinal), Maximum + Prefix, 1);
            pair = [embedding.Lookup("embed_tokens", ids).unsqueeze(0), Pool(prompt)];
            Validate(pair, complete: false);
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            pair = Read(input, complete: false);
            input.ExpectEnd();
        }

        int end = Math.Min(Layers, stage.End - 1);
        var hidden = new CausalTextTower(stage, config, text).Run(pair[0], Layers);
        int length = checked((int)hidden.size(0));
        if (end == Layers) hidden = hidden.narrow(0, Prefix, length - Prefix);
        return [hidden.unsqueeze(0).MoveToOuterDisposeScope(), pair[1].MoveToOuterDisposeScope()];
    }

    private long[] Tokenize(string prompt, int limit, int index)
    {
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory, index, 2);
        var ids = tokenizer.Ids(prompt, true);
        if (ids.Length == 0 || limit < 1) throw new InvalidDataException("Empty token sequence.");
        if (ids.Length <= limit) return ids;
        // Truncate only the input sequence. Preserve an EOS that the tokenizer adds
        // after truncation, independently of any literal EOT in the template.
        var specials = tokenizer.Ids("", true);
        bool hasSuffix = specials.Length > 0 && ids[^1] == specials[^1] &&
            (specials.Length > 1 || ids[0] != specials[0]);
        var kept = ids[..limit];
        if (hasSuffix) kept[^1] = ids[^1];
        return kept;
    }

    private Tensor Pool(string prompt)
    {
        using var scope = NewDisposeScope();
        using var weights = stage.Weights.Component("text_encoder_2");
        long[] ids = Tokenize(prompt, clip.MaxPositionEmbeddings, 2);
        int eos = clip.EosTokenId == 2 ? Array.IndexOf(ids, ids.Max()) : Array.IndexOf(ids, (long)clip.EosTokenId);
        if (eos < 0) throw new InvalidDataException("The pooled tokenizer did not supply an end of text.");
        var config = Configuration.Read<ClipTower>(stage.Model, "text_encoder_2.config.json");
        var tower = new ClipBlocks(weights, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        const string root = "text_model.";
        var hidden = weights.Lookup(root + "embeddings.token_embedding", ids).unsqueeze(0);
        hidden = weights.AddPositions(hidden, root + "embeddings.position_embedding.weight");
        for (int i = 0; i < clip.NumHiddenLayers; i++)
        {
            using var previous = hidden;
            hidden = tower.Layer(previous, $"{root}encoder.layers.{i}", config, causal: true);
        }
        return weights.Norm(hidden.select(1, eos), root + "final_layer_norm", clip.LayerNormEps)
            .MoveToOuterDisposeScope();
    }
}
