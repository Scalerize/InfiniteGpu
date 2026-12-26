using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal interface IPairedSequenceModel : ISequenceModel
{
    Tensor Embed(long[] ids, bool encoder, int offset);
    Tensor Decoder(Tensor input, Tensor encoded, int offset, DecoderMemory? cache);
    Tensor NormalizeDecoder(Tensor hidden);
    PipelineReply RunSection();
}

/// <summary>Teacher forcing makes each hypothesis independent, including all decoder layers.</summary>
internal sealed class SequenceClassification(StageContext stage, SequenceConfiguration config)
{
    private readonly IPairedSequenceModel _model = config.SequenceClassifier is { RelativeWidth: > 0 }
        ? new T5Transformer(stage, Configuration.Read<T5Configuration>(stage.Model))
        : new SequenceTransformer(stage, config);
    private readonly int _head = checked(1 + config.EncoderLayers + config.DecoderLayers);

    internal PipelineReply Run()
    {
        if (stage.Last != stage.Runs(_head)) throw new InvalidDataException("Incorrect sequence classifier partition.");
        if (stage.Section != null) return _model.RunSection();
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        if (source != null && sink != null)
        {
            while (!source.End)
            {
                using var scope = NewDisposeScope();
                Forward(source, sink, null);
            }
            return new(Format: "igpa");
        }

        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        var encoder = Configuration.Read<EncoderConfiguration>(stage.Model) with { TypeVocabSize = 0 };
        var inputs = new EncoderInputs(stage, encoder, tokenizer);
        var head = new EncoderHead(stage, encoder, tokenizer, inputs, "");
        bool any = false;
        foreach (var row in inputs.Read())
        {
            using var scope = NewDisposeScope();
            any = true;
            if (row.Ids[^1] != config.EosTokenId)
                throw new InvalidDataException("The tokenizer must end each sequence with the configured EOS token.");
            var logits = Forward(source, sink, row.Ids);
            if (logits is not null) head.AddLogits(row, logits);
        }
        source?.ExpectEnd();
        if (!any) throw new InvalidDataException("No text tokens.");
        return stage.Last ? head.Result() : new(Format: "igpa");
    }

    // Both sequences are embedded before the first block. The encoder travels
    // unchanged through the decoder stack and supplies its cross-attention keys.
    internal static PipelineReply Section(StageContext stage, int encoders, int decoders, int width, int positions,
        int heads, int expansion, Func<Tensor, Tensor?, Tensor> project, Func<Tensor, Tensor, Tensor> merge)
    {
        int layers = checked(encoders + decoders);
        bool decoder = stage.Start > encoders;
        var section = stage.Section!;
        bool cross = section.Second(decoder);
        Tensor? encoder = null;
        return TensorSectionRunner.Run(stage, layers, width, positions, heads, expansion, x => project(x, encoder), merge,
            [ActivationLimit.Floats(3, positions, width)], Validate, hiddenIndex: decoder ? 1 : 0, pairedAttention: decoder,
            terminal: stage.Start == layers && !section.Attention ? x => x.select(1, x.size(1) - 1) : null);

        void Validate(Tensor[] frame)
        {
            if (!frame[0].shape.AsSpan().SequenceEqual(frame[1].shape))
                throw new InvalidDataException("Invalid paired encoder and decoder sequences.");
            if (cross) encoder = frame[0];
        }
    }

    private Tensor? Forward(ActivationStream? source, ActivationStream? sink, long[]? ids)
    {
        stage.Cancellation.ThrowIfCancellationRequested();
        if (stage.Start == _head)
        {
            var pooled = source!.Read(1)[0];
            if (pooled.dtype != ScalarType.Float32 || !pooled.shape.AsSpan().SequenceEqual([1L, config.Width]))
                throw new InvalidDataException("Invalid decoder output.");
            return Logits(pooled);
        }

        Tensor encoder, decoder;
        if (source == null)
        {
            encoder = _model.Embed(ids!);
            var shifted = new long[ids!.Length];
            shifted[0] = config.DecoderStartTokenId;
            ids.AsSpan(0, ids.Length - 1).CopyTo(shifted.AsSpan(1));
            decoder = _model.Embed(shifted, false, 0);
        }
        else
        {
            var pair = source.Read(2);
            encoder = pair[0];
            decoder = pair[1];
            if (encoder.dtype != ScalarType.Float32 || decoder.dtype != ScalarType.Float32 ||
                encoder.shape is not [1, var length, var width] || width != config.Width ||
                length > Math.Min(config.MaxPositionEmbeddings, stage.Limits.MaxEmbeddingTokens) ||
                ids != null && length != ids.Length || !encoder.shape.AsSpan().SequenceEqual(decoder.shape))
                throw new InvalidDataException("Invalid paired encoder and decoder sequences.");
        }

        if (stage.Start <= config.EncoderLayers) encoder = _model.Encode(encoder);
        if (stage.End > 1 + config.EncoderLayers) decoder = _model.Decoder(decoder, encoder, 0, null);
        if (stage.End < _head)
        {
            sink!.Write(encoder, decoder);
            return null;
        }
        // The last source EOS selects one decoder row. A separate head needs no other activations.
        var last = decoder.select(1, decoder.size(1) - 1);
        if (sink == null) return Logits(last);
        sink.Write(last);
        return null;
    }

    private Tensor Logits(Tensor pooled)
    {
        string head = config.SequenceClassifier!.Head;
        var hidden = stage.Weights.Linear(_model.NormalizeDecoder(pooled), head + "dense").tanh();
        return stage.Weights.Linear(hidden, head + "out_proj");
    }
}
