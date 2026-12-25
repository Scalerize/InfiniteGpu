using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>A learned position table belongs to its stage. Only its requested
/// rows are converted, independently of the checkpoint's maximum context.</summary>
internal readonly struct PositionTable
{
    private readonly Tensor? _resident;
    private readonly IMatrixRows? _reader;

    internal PositionTable(Tensor resident)
    {
        if (resident.ndim != 2) throw new InvalidDataException("A position table must be a matrix.");
        _resident = resident;
    }

    internal PositionTable(IMatrixRows reader) => _reader = reader;

    internal Tensor Add(Tensor input, int first, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int count = Check(input, first, ct);
        if (_resident is not null)
            return (input + _resident.narrow(0, first, count)).MoveToOuterDisposeScope();
        var result = input.clone();
        Accumulate(result, first, count, ct);
        return result.MoveToOuterDisposeScope();
    }

    internal void AddInPlace(Tensor destination, int first, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int count = Check(destination, first, ct);
        if (_resident is not null) destination.add_(_resident.narrow(0, first, count));
        else Accumulate(destination, first, count, ct);
    }

    private int Check(Tensor input, int first, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long rows = _reader?.Rows ?? _resident!.size(0);
        long width = _reader?.Columns ?? _resident!.size(1);
        if (first < 0 || input.ndim < 2 || width < 1 || input.size(-1) != width ||
            input.size(-2) < 1 || input.size(-2) > rows - first)
            throw new InvalidDataException("Invalid learned position range.");
        return checked((int)input.size(-2));
    }

    private void Accumulate(Tensor destination, int first, int count, CancellationToken ct)
    {
        if (_reader is IIndexedMatrixRows indexed)
        {
            // Ordered traversal of disk phases must be independent of private input
            // indices. Gather also preserves the fixed transfer schedule on a short prefix.
            Span<int> positions = count <= 128 ? stackalloc int[count] : new int[count];
            for (int i = 0; i < count; ++i) positions[i] = first + i;
            var selected = TiledLinear.Lookup(indexed, positions, ct);
            destination.add_(selected.to(destination.dtype, destination.device));
            return;
        }

        using var phase = PhasedWeights.Open(_reader!, ct);
        int height = Math.Min(count, Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / phase.Rows.Columns));
        var reader = new MatrixTileReader(phase.Rows, destination.dtype);
        using var buffer = reader.Allocate(height);
        bool convert = !destination.is_cpu() || destination.dtype != reader.DType;
        for (int offset = 0; offset < count;)
        {
            ct.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            int take = Math.Min(height, count - offset);
            var tile = buffer.narrow(0, 0, take);
            reader.Read(first + offset, take, tile, ct);
            if (convert) tile = tile.to(destination.dtype, destination.device);
            destination.narrow(-2, offset, take).add_(tile);
            offset += take;
        }
    }
}
