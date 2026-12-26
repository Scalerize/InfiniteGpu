using System.Runtime.CompilerServices;

namespace InfiniteGPU.Compute.Execution;

public sealed partial class DecoderPipeline
{
    /// <summary>One encoded window per session. A negative sentinel denotes an automatic
    /// control token, selected from the preceding segment before appending the remaining prefix.</summary>
    public async IAsyncEnumerable<PredictedToken> GenerateConditionedAsync(int[] prefix, int maxTokens,
        [EnumeratorCancellation] CancellationToken ct = default, int? sourceRows = null)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        _workload.RequireEvaluation();
        var source = _config.CrossAttention ?? throw new InvalidOperationException("This decoder has no source attention.");
        int length = sourceRows ?? source.SourceRows;
        if (length < 1 || length > source.SourceRows || !source.VariableRows && length != source.SourceRows)
            throw new InvalidDataException("Invalid encoder window length.");
        if (prefix.Length != source.PrefixTokens || prefix.Length > _workload.ContextTokens || maxTokens < 1)
            throw new InvalidDataException("Invalid conditional prefix or generation limit.");
        for (int i = 0; i < prefix.Length; ++i)
            if ((uint)prefix[i] >= (uint)_config.VocabSize &&
                (prefix[i] != -1 || source.AutomaticPrefix?[i] != '?'))
                throw new InvalidDataException("Invalid conditional prefix token.");

        await _slots.WaitAsync(ct).ConfigureAwait(false);
        var session = Guid.NewGuid();
        try
        {
            EnsureReady();
            for (int position = 0; position < length;)
            {
                ct.ThrowIfCancellationRequested();
                int rows = Math.Min(length - position, _workload.ChunkTokens);
                var request = new DecoderRequest(DecoderOp.Source, session, position, _version);
                var local = await SendAsync(0, request, ct).ConfigureAwait(false);
                if (_stages[0].Definition.Layers.Slice != null && local.Activations?.Length != (long)rows * _config.HiddenSize)
                    throw new InvalidDataException("Incomplete encoder row transfer.");
                if (_stages.Length > 1)
                {
                    if (local.Activations?.Length != (long)rows * _config.HiddenSize)
                        throw new InvalidDataException("Incomplete encoder row transfer.");
                    var packet = request with { Activations = local.Activations };
                    // Fan the same immutable rows out to independent layers. Reuse the prefill
                    // reservation for concurrent packets rather than buffering one copy per peer.
                    if (_prefillDepth == 1)
                        for (int i = 1; i < _stages.Length; i++)
                            await SendSourceAsync(i, packet, ct).ConfigureAwait(false);
                    else
                        await Parallel.ForEachAsync(Enumerable.Range(1, _stages.Length - 1),
                            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = _prefillDepth },
                            (stage, token) => SendSourceAsync(stage, packet, token)).ConfigureAwait(false);
                }
                position += rows;
            }

            var tokens = prefix.AsSpan().ToArray();
            int offset = 0, emitted = 0;
            while (offset < _workload.ContextTokens)
            {
                ct.ThrowIfCancellationRequested();
                bool prompt = offset < tokens.Length;
                int count = prompt ? Math.Min(_workload.ChunkTokens, tokens.Length - offset) : 1;
                if (prompt)
                {
                    int automatic = tokens.AsSpan(offset, count).IndexOf(-1);
                    if (automatic == 0) throw new InvalidDataException("Unresolved control token.");
                    if (automatic > 0) count = automatic;
                }
                int[] input = prompt ? tokens.AsSpan(offset, count).ToArray() : [tokens[^1]];
                int end = offset + count;
                bool skip = end < tokens.Length && tokens[end] >= 0;
                var reply = await ForwardAsync(DecoderOp.Decode, session, offset, input, ct, skip).ConfigureAwait(false);
                offset = end;
                if (skip) continue;
                if (reply.TokenId < 0 && ProjectionStage == 0)
                    reply = await SendAsync(0, new(DecoderOp.Project, session, offset, _version,
                        Activations: reply.Activations), ct).ConfigureAwait(false);
                if ((uint)reply.TokenId >= (uint)_config.VocabSize || !float.IsFinite(reply.Score))
                    throw new InvalidDataException("Invalid conditional prediction.");
                if (offset < tokens.Length)
                {
                    tokens[offset] = reply.TokenId;
                    continue;
                }
                yield return new(reply.TokenId, reply.Score);
                if (++emitted == maxTokens || _config.IsEnd(reply.TokenId)) yield break;
                tokens[^1] = reply.TokenId;
            }
        }
        finally
        {
            try { await CleanupAsync(new(DecoderOp.Release, session)); }
            finally { _slots.Release(); }
        }
    }

    private async ValueTask SendSourceAsync(int index, DecoderRequest packet, CancellationToken ct)
    {
        var received = await SendAsync(index, packet, ct).ConfigureAwait(false);
        if (received.Activations != null || received.TokenId != -1 || received.Checkpoint != null)
            throw new InvalidDataException("Unexpected encoder row response.");
    }
}
