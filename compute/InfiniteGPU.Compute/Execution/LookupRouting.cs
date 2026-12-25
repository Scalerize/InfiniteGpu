using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Execution;

/// <summary>Route lookup addresses only to the owners of the corresponding tables.
/// Multiple prefill chunks and training microbatches may be in flight simultaneously.</summary>
internal sealed class LookupRouting
{
    private readonly int[] _offsets;
    private readonly int _last;
    private readonly int _width;

    internal static LookupRouting? Create(IDecoderStage[] stages)
    {
        if (stages.Length < 2 || stages[0].Definition.Config.Delta?.Streams?.Lexical is not { } lexical ||
            lexical.Layers.All(i => i < stages[0].Definition.Layers.End)) return null;
        return new(stages, lexical);
    }

    private LookupRouting(IDecoderStage[] stages, PerLayerEmbedding lexical)
    {
        _offsets = new int[stages.Length + 1];
        for (int i = 1; i < stages.Length; i++)
        {
            int width = DecoderPayload.AddressesPerRow(lexical, stages[i].Definition.Layers);
            _offsets[i + 1] = checked(_offsets[i] + width);
            if (width != 0) _last = i;
        }
        _width = _offsets[^1];
    }

    internal int[]? Slice(int stage, int tokens, int[]? rows)
    {
        if (stage > _last) return null;
        if (rows == null || rows.Length != (long)tokens * _width)
            throw new InvalidDataException("Missing layer lookup addresses.");
        int length = checked(tokens * (_offsets[stage + 1] - _offsets[stage]));
        return length == 0 ? null : length == rows.Length ? rows :
            rows.AsSpan(checked(tokens * _offsets[stage]), length).ToArray();
    }

    internal sealed class Pending(LookupRouting routing)
    {
        private readonly Dictionary<(Guid Id, int Offset), int[]> _active = [];

        internal int[]? Forward(int stage, Guid id, int offset, int tokens, DecoderReply response)
        {
            if (stage > routing._last) return null;
            var key = (id, offset);
            int[]? rows = stage == 1 ? response.LookupRows : _active.GetValueOrDefault(key);
            var result = routing.Slice(stage, tokens, rows);
            if (stage == 1 && stage < routing._last) _active.Add(key, rows!);
            else if (stage == routing._last) _active.Remove(key);
            return result;
        }
    }
}
