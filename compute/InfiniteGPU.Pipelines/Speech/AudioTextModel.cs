using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record AudioTextConfiguration(WindowGeometry WindowGeometry, AudioTower? AudioConfig,
    EncoderConfiguration? TextConfig);

/// <summary>Contrast a shared audio embedding with independently encoded labels.</summary>
internal sealed class AudioTextModel(StageContext stage, AudioTextConfiguration config)
{
    internal PipelineReply Run()
    {
        var grid = config.WindowGeometry;
        bool textOnly = stage.Task == "feature-extraction";
        int bridge = textOnly ? 0 : grid.Depth + 1;
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        Tensor? embedding = null;
        if (!textOnly)
        {
            embedding = Audio(grid, bridge, source, sink);
            if (embedding is null) return new(Format: "igpa");
            if (embedding.dtype != ScalarType.Float32 || embedding.shape is not [1, > 0] ||
                grid.ProjectionWidth > 0 && embedding.size(1) != grid.ProjectionWidth)
                throw new InvalidDataException("Invalid audio projection.");
            sink?.Write(embedding);
            if (stage.Task == "audio-feature-extraction")
            {
                source?.ExpectEnd();
                return stage.Last ? PipelineReply.Data(Neural.Floats(embedding)) : new(Format: "igpa");
            }
        }
        var text = config.TextConfig ?? throw new InvalidDataException("Missing text encoder.");
        string[] labels = textOnly ? [stage.Text("text")] : stage.Parameters.Inputs["labels"].EnumerateArray().Select(v =>
            v.GetString() ?? throw new InvalidDataException("Missing label.")).ToArray();
        var encoder = new EncoderModel(stage, text);
        using var tokenizer = stage.Runs(bridge) ? new CheckpointTokenizer(stage.Model, stage.Directory) : null;
        var vectors = new List<Tensor>();
        int limit = Math.Min(text.MaxPositionEmbeddings - text.Start, stage.Limits.MaxEmbeddingTokens);
        for (int i = 0; i < labels.Length; ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            Tensor x;
            if (tokenizer != null)
            {
                long[] ids = tokenizer.Ids(labels[i], true);
                if (ids.Length == 0 || ids.Length > limit) throw new InvalidDataException("Label exceeds the text encoder context.");
                x = encoder.Embed(new(i, ids, new long[ids.Length], 0, ids.Length));
            }
            else
            {
                x = source!.ReadBounded(ActivationLimit.Floats(3, limit, text.Width))[0];
                if (x.dtype != ScalarType.Float32 || x.shape is not [1, var length, var width] ||
                    width != text.Width || length > limit)
                    throw new InvalidDataException("Invalid label sequence.");
            }
            for (int layer = 0; layer < text.Layers; ++layer)
            {
                if (!stage.Runs(bridge + 1 + layer)) continue;
                var next = encoder.Encode(x, layer, null);
                x.Dispose();
                x = next;
            }
            if (sink != null) sink.Write(x);
            else
            {
                var pooled = stage.Weights.Linear(x.select(1, 0), "text_model.pooler.dense").tanh();
                vectors.Add(Project(pooled, "text_projection", text.ProjectionHiddenAct).MoveToOuterDisposeScope());
            }
        }
        source?.ExpectEnd();
        if (!stage.Last) return new(Format: "igpa");
        if (textOnly) return PipelineReply.Data(Neural.Floats(vectors.Single()));
        var scores = embedding!.matmul(cat(vectors.ToArray(), 0).transpose(0, 1)) * stage.Weights["logit_scale_a"].exp();
        var result = Neural.Floats(scores.softmax(-1));
        return Classification.Rank(result, i => labels[i]);
    }

    private Tensor? Audio(WindowGeometry grid, int bridge, ActivationStream? source, ActivationStream? sink)
    {
        if (stage.Start > bridge)
            return source!.ReadBounded(ActivationLimit.Floats(2, 1, grid.ProjectionWidth))[0];
        var tower = config.AudioConfig ?? Configuration.Read<AudioTower>(stage.Model);
        Tensor state;
        if (stage.First) state = new AudioPatches(stage, grid, tower).Embed();
        else
        {
            var (h, w, channels) = grid.PatchesAfter(stage.Start - 1);
            state = source!.ReadBounded(ActivationLimit.Floats(4, checked(h * w), channels))[0];
            if (!state.shape.AsSpan().SequenceEqual([1L, h, w, channels]))
                throw new InvalidDataException("Invalid acoustic grid.");
        }
        source?.ExpectEnd();
        state = new WindowEncoder(stage, grid, tower.LayerNormEps, tower.HiddenAct).Transform(state);
        if (!stage.Runs(bridge))
        {
            sink!.Write(state);
            return null;
        }
        var features = stage.Weights.Norm(state.flatten(1, 2), grid.Root + "norm", tower.LayerNormEps);
        var pooled = features.mean([1]);
        return stage.Weights.Has("audio_projection.linear1.weight") ?
            Project(pooled, "audio_projection", tower.ProjectionHiddenAct) : pooled;
    }

    private Tensor Project(Tensor vector, string path, string activation)
    {
        using var scope = NewDisposeScope();
        var inner = Neural.Activate(stage.Weights.Linear(vector, path + ".linear1"), activation);
        return Neural.Unit(stage.Weights.Linear(inner, path + ".linear2")).MoveToOuterDisposeScope();
    }
}
