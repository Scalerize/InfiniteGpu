using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Token history belongs to the input worker. The receiving worker needs only
/// the row numbers for the tables it owns, in layer, token, head order.</summary>
internal sealed class LayerLookups
{
    private readonly PerLayerEmbedding _layout;
    private readonly int[] _local;
    private readonly NGramRows[] _outgoing;
    private readonly bool _first;

    internal LayerLookups(PerLayerEmbedding layout, TransformerShape shape, StageDefinition definition, StageWeights weights)
    {
        _layout = layout;
        _first = definition.First;
        var range = definition.Layers;
        _local = layout.Layers.Where(i => i >= range.Start && i < range.End).Order().ToArray();
        _outgoing = !_first ? [] : layout.Layers.Where(i => i >= range.End).Order().Select(i =>
            LexicalEmbedding.ReadIndex(weights, FormattableString.Invariant($"{shape.LayerRoot}layers.{i}."), layout)).ToArray();
    }

    internal LookupBatch Receive(DecoderRequest request, int count)
    {
        if (_local.Length == 0)
        {
            if (request.LookupRows != null) throw new InvalidDataException("This stage has no lookup tables.");
            return default;
        }
        if (_first) return new(request.Tokens!, null, count, 1);
        int stride = _layout.Heads;
        if (request.LookupRows == null || request.LookupRows.Length != checked((long)_local.Length * count * stride))
            throw new InvalidDataException("Incorrect number of embedding addresses.");
        return new(request.LookupRows, _local, count, stride);
    }

    internal int[]? Send(DecoderRequest request, SequenceState? sequence, CancellationToken ct)
    {
        if (_outgoing.Length == 0) return null;
        var ids = request.Tokens!;
        int stride = _layout.Heads;
        int size = checked(ids.Length * stride);
        var result = GC.AllocateUninitializedArray<int>(checked(size * _outgoing.Length));
        var state = sequence?.LookupHistory;
        for (int i = 0; i < _outgoing.Length; i++)
        {
            var target = result.AsSpan(i * size, size);
            if (request.SequenceLengths is not { } lengths)
                _outgoing[i].Fill(ids, state == null ? [] : state.Tokens, target, ct);
            else
            {
                int start = 0;
                foreach (int length in lengths)
                {
                    _outgoing[i].Fill(ids.AsSpan(start, length), [], target.Slice(start * stride, length * stride), ct);
                    start += length;
                }
            }
        }
        state?.Advance(ids, _layout);
        return result;
    }
}

internal readonly record struct LookupBatch(int[]? Data, int[]? Layers, int Rows, int Stride, int Start = 0)
{
    internal LookupBatch Keep() => Data == null ? default : this with { Data = [.. Data] };

    internal ReadOnlySpan<int> ForLayer(int layer, int count)
    {
        if (Data == null) return [];
        int index = Layers == null ? 0 : Array.BinarySearch(Layers, layer);
        return index < 0 ? [] : Data.AsSpan(checked((index * Rows + Start) * Stride), checked(count * Stride));
    }
}
