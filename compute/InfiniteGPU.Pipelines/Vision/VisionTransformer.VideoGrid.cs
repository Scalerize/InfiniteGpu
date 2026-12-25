using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class VisionTransformer
{
    private PipelineReply RunVideoGrid(PatchVideoGeometry clip, VideoAttentionGrid grid)
    {
        Tensor x;
        if (stage.First)
        {
            using var stem = Section(clip.Root + "embeddings.");
            x = stem == null ? EmbedVideo(clip) :
                new VisionTransformer(stage with { Weights = stem }, config, clip.Root).EmbedVideo(clip);
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            var fields = input.ReadBounded(ActivationLimit.Floats(3, clip.Tokens, clip.Width), ActivationLimit.Integers());
            input.ExpectEnd();
            x = fields[0];
            if (!x.shape.AsSpan().SequenceEqual([1L, clip.Tokens, clip.Width]) || fields[1].item<int>() != 0)
                throw new InvalidDataException("Invalid tubelet attention transfer.");
        }

        VideoPositionTable? positions = null;
        for (int i = Math.Max(0, stage.Start - 1); i < clip.Layers && stage.Runs(i + 1); ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            string path = $"{clip.Root}layer.{i}.";
            using var section = Section(path);
            positions ??= new VideoPositionTable(clip);
            x = VideoLayer(x, section ?? _weights, path, clip, positions);
        }

        int start = 1 + clip.Layers;
        if (stage.Runs(start))
        {
            using var section = Section(clip.Root + "layernorm.");
            var normalized = (section ?? _weights).Norm(x, clip.Root + "layernorm", config.LayerNormEps);
            x.Dispose();
            x = normalized;
        }
        if (stage.Task == "video-classification")
        {
            for (int i = Math.Max(0, stage.Start - start); i < grid.PoolLayers && stage.Runs(start + i); ++i)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                string path = $"pooler.self_attention_layers.{i}.";
                using var section = Section(path);
                x = VideoLayer(x, section ?? _weights, path, clip, null);
            }
        }
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            output.Write(x, tensor(0));
            return new(Format: "igpa");
        }
        if (stage.Task == "video-feature-extraction") return FeatureMatrixOutput.Write(stage, x);
        if (stage.Task != "video-classification" || clip.Classes <= 0)
            throw new NotSupportedException("Incompatible video output.");
        using var head = stage.MultiBlockStage ? _weights.Section(key => grid.BlockOf(clip, key) == clip.Blocks - 1) : null;
        return VideoQuery(head ?? _weights, clip, x);

        ModelWeights? Section(string path) => stage.MultiBlockStage ? _weights.Section(path) : null;
    }

    private Tensor VideoLayer(Tensor input, ModelWeights weights, string path, PatchVideoGeometry clip,
        VideoPositionTable? positions)
    {
        using var block = NewDisposeScope();
        bool encoder = positions != null;
        string attention = path + (encoder ? "attention." : "self_attn.");
        string query = attention + (encoder ? "query" : "q_proj");
        string key = attention + (encoder ? "key" : "k_proj");
        string value = attention + (encoder ? "value" : "v_proj");
        string output = attention + (encoder ? "proj" : "out_proj");
        int tile = stage.Limits.PrefillChunkTokens;
        var plan = HeadGroupPlan.Select(clip.Tokens, clip.Width, clip.Heads, tile);
        int dense = FeedForwardRows(plan, clip.Tokens, clip.Width, encoder ? clip.Expansion : clip.Grid!.PoolExpansion, 8);
        using (var scope = NewDisposeScope())
        {
            var normalized = weights.Norm(input, path + (encoder ? "norm1" : "layer_norm1"), config.LayerNormEps);
            if (plan.Count != 0)
            {
                var attended = ProjectedHeads.Apply(weights, normalized, query, key, value, clip.Heads,
                    plan, stage.Cancellation, positions == null ? null :
                    (values, heads) => positions.Apply(values, plan.QueryRows, stage.Cancellation, heads));
                normalized.Dispose();
                ProjectedHeads.Project(weights, attended, output, plan.OutputRows(clip.Tokens, clip.Width),
                    stage.Cancellation, input);
            }
            else
            {
                var (q, k, v) = weights.Triple(normalized, query, key, value);
                normalized.Dispose();
                int rows = VideoAttentionGrid.AttentionRows(clip, tile);
                positions?.Apply(q, rows, stage.Cancellation);
                positions?.Apply(k, rows, stage.Cancellation);
                int batch = HeadMajorAttention.BatchHeads(clip.Heads, clip.Tokens, rows);
                var keys = HeadMajorAttention.Split(k, clip.Heads);
                var values = HeadMajorAttention.Split(v, clip.Heads);
                HeadMajorAttention.Apply(q, batch > 0 ? keys.contiguous() : keys, batch > 0 ? values.contiguous() : values,
                    clip.Tokens, rows, batch > 0 ? batch : clip.Heads, stage.Cancellation);
                input.add_(weights.Linear(q, output));
            }
        }
        AddFeedForward(input, rows => VideoFeedForward(weights, rows, path, encoder), dense, plan.Count != 0);
        return input;
    }

    private Tensor VideoFeedForward(ModelWeights weights, Tensor rows, string path, bool encoder)
    {
        var normalized = weights.Norm(rows, path + (encoder ? "norm2" : "layer_norm2"), config.LayerNormEps);
        var hidden = Neural.Activate(weights.Linear(normalized, path + "mlp.fc1"), config.HiddenAct);
        return weights.Linear(hidden, path + "mlp.fc2");
    }

    private PipelineReply VideoQuery(ModelWeights weights, PatchVideoGeometry clip, Tensor x)
    {
        using var scope = NewDisposeScope();
        const string path = "pooler.cross_attention_layer.";
        const string attention = path + "cross_attn.";
        var normalized = weights.Norm(x, path + "layer_norm1", config.LayerNormEps);
        var query = weights["pooler.query_tokens"];
        var q = weights.Linear(query, attention + "q_proj");
        var (k, v) = weights.Pair(normalized, attention + "k_proj", attention + "v_proj");
        var pooled = Attend(q, k, v).add_(query);
        pooled.add_(VideoFeedForward(weights, pooled, path, false));
        var scores = weights.Linear(pooled.squeeze(1), "classifier").softmax(-1);
        return Classification.Rank(Neural.Floats(scores), config.Label, Math.Min(5, clip.Classes));
    }
}
