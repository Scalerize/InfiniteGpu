using InfiniteGPU.Compute.Execution;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal interface IDecoderSource
{
    float[] Read(DecoderRequest request, int rows, CancellationToken ct);
    void Release(Guid session);
}

public sealed partial class DecoderStage
{
    private readonly ConditionalDecoder? _conditional;
    private IDecoderSource? _source;

    internal void AttachSource(IDecoderSource source)
    {
        if (!Definition.First || _conditional == null || _source != null || _sequences.Count > 0)
            throw new InvalidOperationException("Expected a fresh conditional decoder leader.");
        _source = source;
    }

    private DecoderReply Source(DecoderRequest request, CancellationToken ct)
    {
        var spec = _shape.CrossAttention;
        if (spec == null || _conditional == null || request.Position >= spec.SourceRows || _shape.Heads == 0 ||
            Definition.First != (request.Activations == null))
            throw new InvalidDataException("Unexpected encoder activation.");
        if (!_sequences.TryGetValue(request.Session, out var state))
        {
            if (request.Position != 0 || _sequences.Count >= Definition.Workload.EvaluationSlots)
                throw new InvalidOperationException("Encoder session is unavailable or capacity is exhausted.");
            state = new(_shape, Definition.Layers, Definition.Workload, _scratchDirectory, _attentionWorkspace);
            _sequences.Add(request.Session, state);
        }
        try
        {
            if (request.Position != state.SourceRows || state.Length != 0 || state.Cursor is { Rows: > 0 })
                throw new InvalidDataException("Out-of-order encoder activation.");
            int rows = Math.Min(Definition.Workload.ChunkTokens, spec.SourceRows - request.Position);
            var data = Definition.First ? _source?.Read(request, rows, ct) : request.Activations;
            if (spec.VariableRows && data != null)
            {
                int actual = data.Length / _shape.Width;
                if (actual > rows || request.Position % Definition.Workload.ChunkTokens != 0)
                    throw new InvalidDataException("Unexpected partial encoder chunk.");
                rows = actual;
            }
            var hidden = Import(data, rows);
            _conditional.Store(hidden, rows, state, ct);
            if (!Definition.First || Definition.Last && Definition.Layers.Slice == null) return new(_version);
            // The lossless network codec only compacts exact BF16 values. Send the same
            // rows used locally, not the pre-conversion FP32 encoder file.
            return new(_version, Definition.Workload.WeightBytes == 2 ? Export(hidden) : data);
        }
        catch
        {
            ReleaseSequence(request.Session);
            _source?.Release(request.Session);
            throw;
        }
    }

    private void ObservePrefix(SequenceState state, DecoderRequest request)
    {
        if (_conditional == null || !Definition.Projects || request.Tokens == null) return;
        state.Restrictions ??= new(Definition.Config.Generation!, null, Definition.Workload.ContextTokens);
        foreach (int id in request.Tokens) state.Restrictions.Observe(id);
    }

    private DecoderReply ConditionalToken(Tensor scores, SequenceState state)
    {
        var options = Definition.Config.Generation!;
        var spec = _shape.CrossAttention!;
        var values = scores.flatten();
        if (spec.LogitBias) values.add_(_weights["final_logits_bias"].flatten());
        int best;
        bool prompt = state.Length < spec.PrefixTokens;
        if (prompt && options.Languages is { Count: > 0 } languages)
        {
            var ids = languages.Values.ToArray();
            int index = checked((int)values.index_select(0, TokenTensor(ids)).argmax().item<long>());
            best = ids[index];
        }
        else if (prompt) best = checked((int)values.argmax().item<long>());
        else
        {
            if (state.Restrictions == null)
            {
                state.Restrictions = new(options, null, Definition.Workload.ContextTokens);
                if (spec.HistoryTokens > 0)
                    foreach (var token in options.SpeechPrefix(0, _shape.Vocabulary, Definition.Workload.ContextTokens, null))
                        state.Restrictions.Observe(token ?? throw new InvalidDataException("A mutable prefix requires a local projection."));
            }
            best = checked((int)state.Restrictions.Select(values, state.Length == spec.PrefixTokens));
            if (!Definition.First && state.Length < Definition.Workload.ContextTokens)
                state.Restrictions.Observe(best);
        }
        float score = values[best].to_type(ScalarType.Float32).item<float>();
        if (!float.IsFinite(score)) throw new ArithmeticException("Invalid conditional token score.");
        return new(_version, TokenId: best, Score: score);
    }
}
