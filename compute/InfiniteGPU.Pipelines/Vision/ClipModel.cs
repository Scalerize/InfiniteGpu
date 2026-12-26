using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>CLIP and X-CLIP, including cross-frame messaging and video-conditioned text prompts.</summary>
internal sealed partial class ClipModel(StageContext stage, ClipConfiguration config)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly ClipBlocks _blocks = new(stage.Weights,
        config.Contrastive == null ? int.MaxValue : stage.Limits.PrefillChunkTokens, stage.Cancellation);

    private bool Sigmoid => config.ModelType == "siglip";

    internal PipelineReply RunSection()
    {
        bool video = config.ModelType == "xclip";
        bool features = stage.Task is "video-feature-extraction" or "image-feature-extraction";
        var model = ValidateRoute(video, features)?.Contrastive ??
            throw new InvalidDataException("A tensor section requires the contrastive tower dimensions.");
        bool visual = stage.Start < model.Bridge;
        if (stage.Start == model.Bridge || !visual && features)
            throw new InvalidDataException("Unexpected contrastive projection stage.");
        int layer = stage.Start - (visual ? 1 : model.Bridge + 1);
        var tower = visual ? config.VisionConfig : config.TextConfig;
        var geometry = visual ? model.Vision : model.Text;
        string path = (visual ? "vision_model" : "text_model") + $".encoder.layers.{layer}";
        int batch = visual ? model.Frames : ReadLabels().Length;
        var part = stage.Section!;
        return TensorSectionRunner.Run(stage, model.Blocks - 2, geometry.Width, geometry.Positions, geometry.Heads,
            geometry.Expansion, x => part.Attention
                ? _blocks.LayerAttention(x, path, tower, !visual && !Sigmoid, visual && video, part.Count)
                : _blocks.LayerFeedForward(x, path, tower), (x, update) => x + update,
            visual ? null : LabelLimits(model, batch), Validate, batches: batch, singleFrame: true);

        void Validate(Tensor[] frame)
        {
            if (!visual) ValidateLabels(model, frame, batch);
            else if (frame[0].size(1) != geometry.Positions)
                throw new InvalidDataException("Invalid contrastive visual state.");
        }
    }

    internal PipelineReply Run()
    {
        bool video = config.ModelType == "xclip";
        var vision = config.VisionConfig;
        var text = config.TextConfig;
        int bridge = checked(vision.NumHiddenLayers + 1);
        int head = checked(bridge + text.NumHiddenLayers + 1);
        bool features = stage.Task is "video-feature-extraction" or "image-feature-extraction";
        var network = ValidateRoute(video, features);
        var labels = features ? [] : ReadLabels();
        Tensor x;
        Tensor? image = null, prompts = null, last = null;
        if (stage.First)
        {
            using var stem = Weights(0);
            using var pixels = video ? VideoInput.Sample(stage, vision.NumFrames, vision.ImageSize)
                : new ImageProcessor(stage).Load(vision.ImageSize);
            x = Bind(stem)._blocks.Patches(pixels, "vision_model.", vision);
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            var frame = Read(input, stage.Start <= bridge, labels.Length);
            input.ExpectEnd();
            x = frame[0];
            if (frame.Length == 4) (image, prompts, last) = (frame[1], frame[2], frame[3]);
        }
        x = Encode(x, vision, 1, "vision_model.encoder.layers.", video, false);
        if (stage.Runs(bridge))
        {
            using var section = Weights(bridge);
            var projector = Bind(section);
            (image, prompts) = projector.Project(x, video, !features || !stage.Last);
            x.Dispose();
            if (features && stage.Last) return PipelineReply.Data(Neural.Floats(Neural.Unit(image)));
            if (features)
            {
                // Older saved plans retained text stages after a visual-only projection.
                x = zeros(1);
                last = zeros(1);
            }
            else (x, last) = projector.Tokenize(labels);
        }
        if (!features) x = Encode(x, text, bridge + 1, "text_model.encoder.layers.", false, !Sigmoid);
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            if (stage.End <= bridge) output.Write(x);
            else output.Write(x, image!, prompts!, last!);
            return new(Format: "igpa");
        }
        if (!stage.Runs(head) || image is null) throw new InvalidDataException("Incomplete CLIP encoder.");
        if (features) return PipelineReply.Data(Neural.Floats(Neural.Unit(image)));
        using var classifier = Weights(head);
        return Bind(classifier).Classify(x, image, prompts!, last!, video, labels);

        ModelWeights? Weights(int block) => network != null && stage.MultiBlockStage
            ? _weights.Section(key => network.BlockFor(key) == block) : null;

        ClipModel Bind(ModelWeights? weights) => weights == null ? this : new(stage with { Weights = weights }, config);

        Tensor Encode(Tensor state, ClipTower tower, int start, string prefix, bool messages, bool causal)
        {
            for (int i = Math.Max(0, stage.Start - start); i < tower.NumHiddenLayers && stage.Runs(start + i); i++)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                string path = prefix + i;
                using var layer = network != null && stage.MultiBlockStage ? _weights.Section(path + ".") : null;
                var next = Bind(layer)._blocks.Layer(state, path, tower, causal, messages);
                state.Dispose();
                state = next;
            }
            return state;
        }
    }

    private PipelineReply Classify(Tensor x, Tensor image, Tensor prompts, Tensor last, bool video, string[] labels)
    {
        var text = config.TextConfig;
        var final = _weights.Norm(x, "text_model.final_layer_norm", text.LayerNormEps);
        var pooled = final.gather(1, last.view(-1, 1, 1).expand(-1, 1, text.HiddenSize)).squeeze(1);
        var encoded = _weights.Linear(pooled, Sigmoid ? "text_model.head" : "text_projection").unsqueeze(0);
        if (video) encoded = Prompt(encoded, prompts);
        var similarity = Neural.Unit(image).matmul(Neural.Unit(encoded).squeeze(0).transpose(0, 1));
        var logits = similarity * _weights["logit_scale"].exp();
        var scores = Neural.Floats(Sigmoid ? (logits + _weights["logit_bias"]).sigmoid() : logits.softmax(-1));
        return Classification.Rank(scores, i => labels[i]);
    }

    private (Tensor Vector, Tensor Patches) Project(Tensor x, bool video, bool withPrompts)
    {
        using var scope = NewDisposeScope();
        var vision = config.VisionConfig;
        if (Sigmoid)
        {
            var pooled = AttentionPool(x);
            return (pooled.MoveToOuterDisposeScope(), zeros(1).MoveToOuterDisposeScope());
        }
        var cls = _weights.Norm(x.select(1, 0), "vision_model.post_layernorm", vision.LayerNormEps);
        var projection = _weights.Linear(cls, "visual_projection");
        Tensor patches;
        if (video)
        {
            var sequence = projection.unsqueeze(0);
            var hidden = sequence + _weights["mit.position_embedding"];
            var integration = vision with { NumAttentionHeads = vision.MitNumAttentionHeads };
            for (int i = 0; i < vision.MitNumHiddenLayers; i++)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                var next = _blocks.Layer(hidden, $"mit.encoder.layers.{i}", integration);
                hidden.Dispose();
                hidden = next;
            }
            projection = (sequence + hidden).mean([1]);
        }
        if (video && withPrompts)
        {
            var local = _weights.Norm(x.narrow(1, 1, x.size(1) - 1), "prompts_visual_layernorm", vision.LayerNormEps);
            patches = local.matmul(_weights["prompts_visual_projection"]).mean([0], keepdim: true);
        }
        else patches = zeros(1);
        return (projection.MoveToOuterDisposeScope(), patches.MoveToOuterDisposeScope());
    }

    private Tensor AttentionPool(Tensor x)
    {
        using var scope = NewDisposeScope();
        const string head = "vision_model.head.";
        var vision = config.VisionConfig;
        var patches = _weights.Norm(x, "vision_model.post_layernorm", vision.LayerNormEps);
        var probe = _weights[head + "probe"].expand(x.size(0), 1, -1);
        var maps = _weights[head + "attention.in_proj_weight"].chunk(3, 0);
        var offsets = _weights[head + "attention.in_proj_bias"].chunk(3, 0);
        var query = nn.functional.linear(probe, maps[0], offsets[0]);
        var key = nn.functional.linear(patches, maps[1], offsets[1]);
        var value = nn.functional.linear(patches, maps[2], offsets[2]);
        var context = Neural.Attention(query, key, value, vision.NumAttentionHeads);
        var residual = _weights.Linear(context, head + "attention.out_proj");
        var normalized = _weights.Norm(residual, head + "layernorm", vision.LayerNormEps);
        var wide = Neural.Activate(_weights.Linear(normalized, head + "mlp.fc1"), vision.HiddenAct);
        return (residual + _weights.Linear(wide, head + "mlp.fc2")).squeeze(1).MoveToOuterDisposeScope();
    }

    private (Tensor Embeddings, Tensor End) Tokenize(string[] labels)
    {
        using var scope = NewDisposeScope();
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        var groups = labels.Select(label => tokenizer.Ids(label, true)).ToArray();
        int length = Sigmoid ? config.TextConfig.MaxPositionEmbeddings : groups.Max(g => g.Length);
        if (groups.Any(g => g.Length < 1 || g.Length > config.TextConfig.MaxPositionEmbeddings)) throw new InvalidDataException("A label exceeds model positions.");
        var ids = new long[checked(length * labels.Length)];
        // SigLIP attends bidirectionally to all positions, including padding. Its default pad is EOS.
        if (Sigmoid) Array.Fill(ids, config.TextConfig.PadTokenId ?? groups[0][^1]);
        for (int i = 0; i < groups.Length; i++) groups[i].CopyTo(ids, i * length);
        const string prefix = "text_model.embeddings.";
        var x = _weights.Lookup(prefix + "token_embedding", ids).view(groups.Length, length, -1);
        _weights.AddPositionsInPlace(x, prefix + "position_embedding.weight");
        var end = tensor(groups.Select(g => Sigmoid ? length - 1 : g.LongLength - 1).ToArray());
        return (x.MoveToOuterDisposeScope(), end.MoveToOuterDisposeScope());
    }

    private Tensor Prompt(Tensor words, Tensor features)
    {
        using var scope = NewDisposeScope();
        const string root = "prompts_generator.";
        var visual = _weights.Norm(features, root + "layernorm", config.VisionConfig.LayerNormEps);
        var x = words;
        for (int i = 0; i < config.PromptLayers; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            string path = root + $"decoder.{i}.";
            var normalized = _weights.Norm(x, path + "norm1", config.TextConfig.LayerNormEps);
            var residual = x + _blocks.Attention(normalized, path + "cross_attn", config.PromptNumAttentionHeads, context: visual);
            if (i > 0) x.Dispose();
            var y = _weights.Norm(residual, path + "norm3", config.TextConfig.LayerNormEps);
            y = Neural.Activate(_weights.Linear(y, path + "mlp.0"), config.PromptHiddenAct);
            x = (residual + _weights.Linear(y, path + "mlp.3")).MoveToOuterDisposeScope();
        }
        return (words + x * _weights[root + "alpha"]).MoveToOuterDisposeScope();
    }
}
