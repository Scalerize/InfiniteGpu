using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

internal sealed partial class ModelWeights : ICodebookWeights
{
    internal IReadOnlyCollection<WeightSlice> Slices => archive.Tensors;
    Tensor IGatedWeights.Project(Tensor input, string name, CancellationToken ct) => Project(input, name);
    Tensor ICodebookWeights.Lookup(string name, int[] ids, CancellationToken ct) => Lookup(name, ids);

    private readonly bool _hasGgml = archive.Tensors.Any(t => t.Ggml.HasValue);
    private BlockMatrixIndex? _compressed = compressed;
    private BlockMatrixIndex Compressed => _compressed ??= new(archive.Tensors);
    private readonly Dictionary<string, IMatrixRows> _rows = new(StringComparer.Ordinal);

    private bool Streamed(WeightSlice slice) =>
        streamFromBytes > 0 && slice.Ggml == null && (_filters is { } filters && slice.Dimensions.Length >= 3
            ? filters.ResidentBytes(slice) : ProjectionTiles.ResidentBytes(slice, extendedStreaming)) >= streamFromBytes;

    // Interpolated spatial grids still need an entire table. Their resident cost
    // is included in the plan. Text positions and linear projections use rows.
    private Tensor ReadTable(WeightSlice slice, Tensor? destination)
    {
        var key = slice.Name[prefix.Length..];
        var rows = OpenRows(key) ?? throw new InvalidDataException("Missing packed table.");
        if (slice.Dimensions.Length != 2 || destination is not null)
            throw new NotSupportedException("Packed coefficients cannot be used as a fused table.");
        var result = CpuStorage.Parameter([rows.Rows, rows.Columns], ScalarType.Float32, CPU);
        CopyRows(key, 0, result);
        return result;
    }

    private IMatrixRows? OpenRows(string key)
    {
        // The same embedding can be looked up and projected on every decoding step. Cache only
        // its slice reader, never its expanded rows, for the lifetime of the stage or component.
        if (_rows.TryGetValue(key, out var reader)) return reader;
        if (Compressed.For(prefix + key) is { } compressed)
        {
            if (!Has(key)) throw new InvalidDataException("A packed projection is outside the current weight section.");
            reader = new BlockMatrixReader(compressed);
        }
        else
        {
            if (streamFromBytes == 0 && !_hasGgml) return null;
            var slice = archive.Resolve(prefix + key);
            if (slice.Ggml is { } encoding) reader = new GgufMatrixRows(slice, encoding);
            else if (Streamed(slice)) reader = new DenseMatrixRows(slice);
            else return null;
        }
        _rows.Add(key, reader);
        return reader;
    }

    private Tensor Project(Tensor input, string name) => Project(input, name, Optional(name + ".bias"));

    internal Tensor Project(Tensor input, string name, Tensor? bias)
    {
        string key = name + ".weight";
        var rows = OpenRows(key);
        return rows == null ? Linear(input, this[key], bias) : TiledLinear.Project(rows, input, bias, cancellation);
    }

    internal Tensor ProjectRows(Tensor input, string name, int firstRow, int rowCount)
    {
        string key = name + ".weight";
        var bias = Optional(name + ".bias");
        var rows = OpenRows(key);
        if (rows != null) return TiledLinear.Project(rows, input, bias, cancellation, firstRow, rowCount);
        using var scope = NewDisposeScope();
        var matrix = this[key];
        if (firstRow < 0 || rowCount < 1 || firstRow > matrix.size(0) - rowCount)
            throw new InvalidDataException("Invalid projection row range.");
        return Linear(input, matrix.narrow(0, firstRow, rowCount), bias?.narrow(0, firstRow, rowCount))
            .MoveToOuterDisposeScope();
    }

    // Keep a view for resident tables. For a streamed checkpoint only the signed
    // distances reachable from this window are retained through its attention tiles.
    internal Tensor TableRows(string key, int first, int count)
    {
        using var scope = NewDisposeScope();
        cancellation.ThrowIfCancellationRequested();
        var rows = OpenRows(key);
        if (first < 0 || count < 1 || first > (rows?.Rows ?? this[key].size(0)) - count)
            throw new InvalidDataException("Invalid relative position table range.");
        if (rows == null) return this[key].narrow(0, first, count).MoveToOuterDisposeScope();
        var result = CpuStorage.Parameter([count, rows.Columns], ScalarType.Float32, CPU);
        CopyRows(key, first, result);
        return result.MoveToOuterDisposeScope();
    }

    // Consecutive rows of a learned table can be decoded straight into the residual stream.
    // Keep the same shape checks for mapped weights and files read in bounded chunks.
    internal void CopyRows(string key, int first, Tensor destination)
    {
        if (first < 0 || !destination.is_cpu() || destination.dtype != ScalarType.Float32 ||
            !destination.is_contiguous() || destination.shape is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue / sizeof(float)])
            throw new InvalidDataException("Invalid destination for table rows.");
        int count = (int)destination.size(0);
        int columns = (int)destination.size(1);
        var source = OpenRows(key);
        if (source is null)
        {
            var table = archive.Resolve(prefix + key);
            if (table.Dimensions is not [var available, var width] || width != columns || first > available - count)
                throw new InvalidDataException("Invalid table row range.");
            using var rows = this[key].narrow(0, first, count);
            destination.copy_(rows);
            return;
        }
        if (source.Columns != columns || first > source.Rows - count)
            throw new InvalidDataException("Invalid table row range.");
        int step = Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / columns);
        for (int i = 0; i < count;)
        {
            int length = Math.Min(step, count - i);
            using var rows = destination.narrow(0, i, length);
            source.ReadRows(first + i, length, MemoryMarshal.Cast<byte, float>(rows.bytes), cancellation);
            i += length;
        }
    }

    internal Tensor Lookup(string name, int[] ids)
    {
        string key = name + ".weight";
        var rows = OpenRows(key);
        return rows == null ? this[key].index_select(0, tensor(ids, dtype: ScalarType.Int64, device: CPU)) :
            TiledLinear.Lookup(rows, ids, cancellation);
    }

    internal Tensor Lookup(string name, long[] ids)
    {
        string key = name + ".weight";
        var rows = OpenRows(key);
        return rows == null ? this[key].index_select(0, tensor(ids)) :
            TiledLinear.Lookup(rows, Array.ConvertAll(ids, id => checked((int)id)), cancellation);
    }

    internal Tensor Lookup(string name, long id)
    {
        string key = name + ".weight";
        var rows = OpenRows(key);
        return rows == null ? this[key].narrow(0, id, 1) : TiledLinear.Lookup(rows, [checked((int)id)], cancellation);
    }

    private PositionTable Positions(string key) =>
        OpenRows(key) is { } rows ? new(rows) : new(this[key]);

    internal Tensor AddPositions(Tensor input, string key, int first = 0) =>
        Positions(key).Add(input, first, cancellation);

    internal void AddPositionsInPlace(Tensor destination, string key, int first = 0) =>
        Positions(key).AddInPlace(destination, first, cancellation);
}
