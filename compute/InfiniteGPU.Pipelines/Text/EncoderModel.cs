using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>BERT-family execution. The embedding table, encoder blocks and head can reside on different nodes.</summary>
internal sealed class EncoderModel(StageContext stage, EncoderConfiguration config)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly string _root = FindRoot(stage.Weights);

    private static string FindRoot(ModelWeights weights)
    {
        foreach (var key in weights.Names)
        foreach (string marker in new[] { "embeddings.word_embeddings.", "encoder.layer.", "transformer.layer.", "pooler.dense." })
        {
            int position = key.IndexOf(marker, StringComparison.Ordinal);
            if (position >= 0) return key[..position];
        }
        return "";
    }

    public PipelineReply Run()
    {
        if (!stage.First && !stage.Last)
            return ActivationStream.TransformRows(stage, config.Width, config.MaxPositionEmbeddings, Layers);
        var marker = stage.Task == "fill-mask" ? EncoderMask.Load(config.ModelType, config.MaskToken,
            config.MaskTokenId, stage.Model, stage.Limits.MaxMetadataMiB << 20, stage.Cancellation) : null;
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory, marker?.Text);
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        string table = _root + "embeddings.token_type_embeddings.weight";
        var inputConfig = stage.First && config.TypeVocabSize > 1 && _weights.Has(table) &&
            _weights.Describe(table).Dimensions[0] == 1 ? config with { TypeVocabSize = 1 } : config;
        var inputs = new EncoderInputs(stage, inputConfig, tokenizer);
        var head = new EncoderHead(stage, config, tokenizer, inputs, _root, marker);
        if (stage.Last != stage.Runs(config.Layers + 1)) throw new InvalidDataException("Incorrect encoder partition.");
        bool any = false;
        foreach (var row in inputs.Read())
        {
            using var scope = NewDisposeScope();
            any = true;
            var hidden = source == null ? Embed(row) : source.ReadBounded(ActivationLimit.Floats(3, row.Ids.Length, config.Width))[0];
            if (hidden.dtype != ScalarType.Float32 || !hidden.shape.AsSpan().SequenceEqual([1L, row.Ids.Length, config.Width]))
                throw new InvalidDataException("Unexpected encoder input shape.");
            hidden = Layers(hidden);
            if (sink != null) sink.Write(hidden);
            else head.Add(row, hidden);
        }
        source?.ExpectEnd();
        if (!any) throw new InvalidDataException("No text tokens.");
        return stage.Last ? head.Result() : new(Format: "igpa");
    }

    private Tensor Layers(Tensor hidden)
    {
        int first = Math.Max(0, stage.Start - 1), end = Math.Min(config.Layers, stage.End - 1);
        var bias = first < end ? Bias(hidden) : null;
        for (int layer = first; layer < end; layer++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = Encode(hidden, layer, bias);
            hidden.Dispose();
            hidden = next;
        }
        return hidden;
    }

    private Tensor? Bias(Tensor hidden) => config.ModelType == "mpnet" &&
        config.PositionEmbeddingType is not ("relative_key" or "relative_key_query")
            ? PositionBias(checked((int)hidden.size(1))) : null;

    internal PipelineReply RunSection()
    {
        var part = stage.Section!;
        string prefix = Prefix(stage.Start - 1);
        return TensorSectionRunner.Run(stage, config.Layers, config.Width, config.MaxPositionEmbeddings,
            config.Heads, config.Expansion,
            x => part.Attention ? Attend(x, prefix, Bias(x), part.Count) : Project(x, prefix),
            (x, update) => Merge(x, update, prefix, part.Attention));
    }

    internal Tensor Embed(EncoderWindow row)
    {
        using var scope = NewDisposeScope();
        string prefix = _root + "embeddings.";
        Tensor Table(string name, long[] indices) => _weights.Lookup(prefix + name, indices);
        var hidden = Table("word_embeddings", row.Ids);
        if (config.PositionEmbeddingType == "absolute")
            _weights.AddPositionsInPlace(hidden, prefix + "position_embeddings.weight", config.Start);
        if (_weights.Has(prefix + "token_type_embeddings.weight")) hidden.add_(Table("token_type_embeddings", row.Types));
        if (row.Boxes is { } boxes)
        {
            long[] Axis(int i) => boxes.Select(box => box[i]).ToArray();
            hidden.add_(Table("x_position_embeddings", Axis(0)));
            hidden.add_(Table("y_position_embeddings", Axis(1)));
            hidden.add_(Table("x_position_embeddings", Axis(2)));
            hidden.add_(Table("y_position_embeddings", Axis(3)));
            hidden.add_(Table("w_position_embeddings", boxes.Select(b => b[2] - b[0]).ToArray()));
            hidden.add_(Table("h_position_embeddings", boxes.Select(b => b[3] - b[1]).ToArray()));
        }
        hidden = _weights.Norm(hidden, prefix + "LayerNorm", config.LayerNormEps);
        if (_weights.Has(_root + "embeddings_project.weight")) hidden = _weights.Linear(hidden, _root + "embeddings_project");
        return hidden.unsqueeze(0).MoveToOuterDisposeScope();
    }

    internal Tensor Encode(Tensor x, int layer, Tensor? bias)
    {
        using var scope = NewDisposeScope();
        string prefix = Prefix(layer);
        Tensor residual;
        using (NewDisposeScope())
            residual = Merge(x, Attend(x, prefix, bias, config.Heads), prefix, true).MoveToOuterDisposeScope();
        return Neural.TransformRows(residual, stage.Limits.PrefillChunkTokens, stage.Cancellation,
            (rows, _) => Merge(rows, Project(rows, prefix), prefix, false)).MoveToOuterDisposeScope();
    }

    private string Prefix(int layer) => _root + (config.ModelType == "distilbert"
        ? $"transformer.layer.{layer}." : $"encoder.layer.{layer}.");

    private Tensor Merge(Tensor input, Tensor contribution, string prefix, bool attention)
    {
        string norm = attention ? config.ModelType switch
        {
            "distilbert" => "sa_layer_norm", "mpnet" => "attention.LayerNorm", _ => "attention.output.LayerNorm"
        } : config.ModelType == "distilbert" ? "output_layer_norm" : "output.LayerNorm";
        return _weights.Norm(input + contribution, prefix + norm, config.LayerNormEps);
    }

    private Tensor Attend(Tensor x, string prefix, Tensor? bias, int heads)
    {
        using var scope = NewDisposeScope();
        bool distil = config.ModelType == "distilbert";
        bool mpnet = config.ModelType == "mpnet";
        string attention = prefix + (distil ? "attention." : mpnet ? "attention.attn." : "attention.self.");
        var (q, k, v) = _weights.Triple(x, attention + (distil ? "q_lin" : mpnet ? "q" : "query"),
            attention + (distil ? "k_lin" : mpnet ? "k" : "key"),
            attention + (distil ? "v_lin" : mpnet ? "v" : "value"));
        Func<long, long, Tensor>? relative = bias is null ? null :
            (first, rows) => RelativePositions.Rows(bias, first, rows);
        if (config.PositionEmbeddingType is "relative_key" or "relative_key_query")
            relative = RelativeBias(q, k, attention, heads);
        var attended = Neural.AttentionRows(q, k, v, heads, stage.Limits.PrefillChunkTokens,
            stage.Cancellation, relative);
        return _weights.Linear(attended, prefix + (distil ? "attention.out_lin" :
            mpnet ? "attention.attn.o" : "attention.output.dense")).MoveToOuterDisposeScope();
    }

    private Tensor Project(Tensor rows, string prefix)
    {
        bool distil = config.ModelType == "distilbert";
        var hidden = Neural.Activate(_weights.Linear(rows, prefix + (distil ? "ffn.lin1" : "intermediate.dense")),
            config.Activation ?? config.HiddenAct);
        return _weights.Linear(hidden, prefix + (distil ? "ffn.lin2" : "output.dense"));
    }

    private Func<long, long, Tensor> RelativeBias(Tensor q, Tensor k, string prefix, int heads)
    {
        int length = checked((int)q.size(1));
        var table = _weights.TableRows(prefix + "distance_embedding.weight",
            config.MaxPositionEmbeddings - length, checked(2 * length - 1));
        Tensor Split(Tensor x) => x.view(1, length, heads, -1).transpose(1, 2);
        var query = Split(q);
        var key = config.PositionEmbeddingType == "relative_key_query" ? Split(k) : null;
        return (first, rows) => RelativeScores.Learned(query, key, table, length - 1, first, rows, stage.Cancellation);
    }

    private Tensor PositionBias(int length)
    {
        string key = _root + "encoder.relative_attention_bias";
        int buckets = checked((int)_weights.Describe(key + ".weight").Dimensions[0]);
        return RelativePositions.Distances(_weights, key, length, buckets, 128, bidirectional: true);
    }
}
