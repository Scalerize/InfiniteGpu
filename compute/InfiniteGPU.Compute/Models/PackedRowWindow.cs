using System.Buffers;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Reuse the existing source buffer across consecutive conversion tiles.
/// The window belongs to one projection and must close before releasing its source.</summary>
public sealed class PackedRowWindow : IBFloat16Rows
{
    private readonly BlockMatrixReader _source;
    private readonly int _start, _end, _capacity;
    private byte[]? _buffer;
    private int _first;
    private int _count;
    internal int Fills { get; private set; }
    public bool SupportsBFloat16 => _source.SupportsBFloat16;
    public float? ActivationScale => _source.ActivationScale;
    public ActivationQuantization? Activation => _source.Activation;
    public int Rows => _source.Rows;
    public int Columns => _source.Columns;

    internal PackedRowWindow(BlockMatrixReader source, int start, int end, int capacity)
    {
        _source = source;
        _start = start;
        _end = end;
        _capacity = capacity;
        _buffer = ArrayPool<byte>.Shared.Rent(checked(capacity * source.Stride));
    }

    public static PackedRowWindow? Open(IMatrixRows rows, int first, int count, int tileRows)
    {
        if (rows is not BlockMatrixReader source) return null;
        if (first < 0 || count <= 0 || first > rows.Rows - count || tileRows <= 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        int tiles = PipelinePlanner.ConversionBufferBytes / source.Stride / tileRows;
        if (tiles < 2 || count <= tileRows) return null;
        // Interleave reads from the separate value/scale planes. Keep at least a
        // pair of tiles together while leaving room for the decoded tile in cache.
        int window = Math.Max(2, tiles / 2);
        return new(source, first, first + count, Math.Min(count, tileRows * window));
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken ct) =>
        Read(first, count, target, default, ct);

    public void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken ct)
    {
        if (!SupportsBFloat16) throw new NotSupportedException("Direct BF16 decoding is unavailable.");
        Read(first, count, default, target, ct);
    }

    private void Read(int first, int count, Span<float> target, Span<ushort> reduced, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_buffer == null, this);
        if (first < _start || count < 0 || first > _end - count ||
            target.Length + reduced.Length != (long)count * Columns)
            throw new ArgumentOutOfRangeException(nameof(first));
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (first < _first || first >= _first + _count)
            {
                _count = 0;
                int height = Math.Min(_capacity, _end - first);
                _source.ReadTile(first, height, _buffer);
                ct.ThrowIfCancellationRequested();
                _first = first;
                _count = height;
                Fills++;
            }
            int offset = first - _first;
            int take = Math.Min(count, _count - offset);
            int size = take * Columns;
            if (reduced.IsEmpty)
            {
                _source.UnpackRows(_buffer, _count, offset, take, target[..size], default);
                target = target[size..];
            }
            else
            {
                _source.UnpackRows(_buffer, _count, offset, take, default, reduced[..size]);
                reduced = reduced[size..];
            }
            first += take;
            count -= take;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _buffer, null) is { } buffer)
            ArrayPool<byte>.Shared.Return(buffer);
    }
}
