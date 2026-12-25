using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Expose only the prevalidated readers owned by this stage. All row access
/// stays inside the worker, including when a table occupies successive disk phases.</summary>
internal interface ILexicalTables
{
    IMatrixRows? Table(string name);
}

internal sealed partial class StageWeights : ILexicalTables
{
    IMatrixRows? ILexicalTables.Table(string name) => _readers.GetValueOrDefault(name + ".weight");
}

internal sealed partial class LexicalEmbedding
{
    private readonly record struct Partition(string Name, IMatrixRows? Reader);

    private Tensor Lookup(Tensor state, ReadOnlySpan<int> tokens, ReadOnlySpan<int> previous, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int count = checked((int)state.size(0) * _geometry.Heads);
        Span<long> order = count <= 128 ? stackalloc long[count] : new long[count];
        if (_indices != null) _indices.Fill(tokens, previous, order, ct);
        else
        {
            for (int i = 0; i < count; ++i)
            {
                if ((uint)tokens[i] >= (uint)_geometry.Rows) throw new InvalidDataException("Invalid layer embedding row.");
                order[i] = ((long)tokens[i] << 32) | (uint)i;
            }
        }
        order.Sort();

        var result = empty(state.size(0), _geometry.Width, dtype: ScalarType.Float32, device: CPU);
        var target = MemoryMarshal.Cast<byte, float>(result.bytes);
        int start = 0;
        for (int i = 0; i < _tables.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            int origin = i * _geometry.RowsPerPart;
            int end = origin + _geometry.RowsPerPart;
            int next = start;
            while (next < order.Length && order[next] >> 32 < end) ++next;
            var rows = order[start..next];
            var table = _tables[i];
            // Even an unused partition must visit its assigned phases. Empty intervals
            // have no local reads and produce no observable identifier-dependent request.
            if (table.Reader is { } reader)
            {
                using var lease = PhasedWeights.Open(reader, ct);
                if (lease.Rows is IIndexedMatrixRows indexed)
                    Gather(indexed, rows, origin, target, ct);
                else
                    Scatter(lease.Rows, rows, origin, target, ct);
            }
            else if (!rows.IsEmpty)
                Resident(table.Name, rows, origin, target, ct);
            start = next;
        }
        if (start != order.Length) throw new InvalidDataException("N-gram row outside its table.");
        return result.to(state.dtype, state.device).MoveToOuterDisposeScope();
    }

    private static void Scatter(IMatrixRows reader, ReadOnlySpan<long> rows, int origin, Span<float> target,
        CancellationToken ct)
    {
        int prior = -1;
        Span<float> previous = default;
        foreach (long item in rows)
        {
            int row = (int)(item >> 32) - origin;
            var destination = target.Slice(unchecked((int)item) * reader.Columns, reader.Columns);
            if (row == prior) previous.CopyTo(destination);
            else reader.ReadRows(row, 1, destination, ct);
            prior = row;
            previous = destination;
        }
    }

    private static void Gather(IIndexedMatrixRows reader, ReadOnlySpan<long> rows, int origin,
        Span<float> target, CancellationToken ct)
    {
        if (rows.IsEmpty)
        {
            reader.Gather([], [], ct);
            return;
        }
        using var scope = NewDisposeScope();
        Span<int> indices = rows.Length <= 128 ? stackalloc int[rows.Length] : new int[rows.Length];
        for (int i = 0; i < rows.Length; ++i) indices[i] = (int)(rows[i] >> 32) - origin;
        var batch = empty(rows.Length, reader.Columns, dtype: ScalarType.Float32, device: CPU);
        var values = MemoryMarshal.Cast<byte, float>(batch.bytes);
        reader.Gather(indices, values, ct);
        Restore(rows, values, target, reader.Columns);
    }

    private void Resident(string name, ReadOnlySpan<long> rows, int origin, Span<float> target, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var indices = new int[rows.Length];
        for (int i = 0; i < rows.Length; ++i) indices[i] = (int)(rows[i] >> 32) - origin;
        var batch = _weights.Lookup(name, indices, ct).to(ScalarType.Float32, CPU).contiguous();
        Restore(rows, MemoryMarshal.Cast<byte, float>(batch.bytes), target, _geometry.RowWidth);
    }

    private static void Restore(ReadOnlySpan<long> rows, ReadOnlySpan<float> values, Span<float> target, int columns)
    {
        for (int i = 0; i < rows.Length; ++i)
            values.Slice(i * columns, columns).CopyTo(target[(unchecked((int)rows[i]) * columns)..]);
    }
}
