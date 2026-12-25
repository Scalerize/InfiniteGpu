using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Choose the staging precision once per projection. Native BF16 readers can write
/// directly into CPU weights or a half-sized transfer tile without a second FP32 matrix.</summary>
internal readonly struct MatrixTileReader
{
    private readonly IMatrixRows _rows;
    private readonly IBFloat16Rows? _reduced;

    internal MatrixTileReader(IMatrixRows rows, ScalarType requested)
    {
        _rows = rows;
        _reduced = requested == ScalarType.BFloat16 &&
            rows is IBFloat16Rows { SupportsBFloat16: true } reduced ? reduced : null;
    }

    internal ScalarType DType => _reduced == null ? ScalarType.Float32 : ScalarType.BFloat16;

    internal Tensor Allocate(int height) => empty(height, _rows.Columns, dtype: DType, device: CPU);

    internal void Read(int first, int count, Tensor tile, CancellationToken ct)
    {
        if (_reduced != null)
            _reduced.ReadBFloat16Rows(first, count, MemoryMarshal.Cast<byte, ushort>(tile.bytes), ct);
        else
            _rows.ReadRows(first, count, MemoryMarshal.Cast<byte, float>(tile.bytes), ct);
    }
}
