using System.Buffers;
using System.Buffers.Binary;
using InfiniteGPU.Compute.Planning;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

/// <summary>Decode a bounded interval of physical rows. The caller supplies
/// the same logical tile as for a dense, GGML or block-scaled projection.</summary>
public static class CalibratedRows
{
    public static bool IsDescriptor(WeightSlice tensor) => tensor.DType switch
    {
        "U8" => tensor.Name.EndsWith(".comfy_quant", StringComparison.Ordinal) || AmaLayout.IsIndex(tensor.Name),
        "I32" => FitqProjection.IsInput(tensor.Name),
        "F8_E4M3" => CalibratedProjection.IsScale(tensor.Name),
        _ => false
    };

    public static bool Streams(SafeTensorArchive archive, WeightSlice tensor)
    {
        if (CalibratedProjection.IsSide(tensor.Name) ||
            tensor.Name.EndsWith(".comfy_quant", StringComparison.Ordinal)) return true;
        if (tensor.Name.EndsWith(".weight_scale", StringComparison.Ordinal) &&
            archive.Contains(tensor.Name[..^"weight_scale".Length] + FitqProjection.Input)) return true;
        if (tensor.DType is not ("U8" or "I8" or "I32") || !tensor.Name.EndsWith(".weight", StringComparison.Ordinal)) return false;
        string stem = tensor.Name[..^"weight".Length];
        return archive.Contains(stem + "weight_s_rel") || archive.Contains(stem + "cublas_scale") ||
            archive.Contains(stem + AmaLayout.Index) || archive.Contains(stem + FitqProjection.Input);
    }

    public static IMatrixRows? Open(SafeTensorArchive archive, string key, BlockMatrix? compressed)
    {
        if (!key.EndsWith(".weight", StringComparison.Ordinal)) return null;
        string stem = key[..^"weight".Length];
        if (archive.Contains(stem + FitqProjection.Input))
        {
            if (compressed != null) throw FitqProjection.Invalid();
            return new FitqRows(FitqProjection.Bind(archive.Resolve(key), k => archive.Contains(k) ? archive.Resolve(k) : null));
        }
        if (archive.Contains(stem + AmaLayout.Index))
        {
            if (compressed != null) throw AmaLayout.Invalid();
            return new AmaRows(AmaProjection.Bind(archive.Resolve(key), k => archive.Contains(k) ? archive.Resolve(k) : null));
        }
        if (compressed is { Encoding: BlockEncoding.Int8 } && archive.Contains(stem + "comfy_quant"))
        {
            int group = ProjectionMarker.Rotation(archive.Resolve(stem + "comfy_quant"),
                "int8_tensorwise", compressed.Columns);
            return group == 0 ? new BlockMatrixReader(compressed) : new RotatedRows(new BlockMatrixReader(compressed), group);
        }
        if (!archive.Contains(stem + "cublas_scale") && !archive.Contains(stem + "weight_s_rel")) return null;
        if (compressed != null) throw new InvalidDataException("A projection has two physical formats.");
        var layout = CalibratedProjection.Bind(archive.Resolve(key), k => archive.Contains(k) ? archive.Resolve(k) : null);
        int rotation = layout.Marker == null ? 0 : ProjectionMarker.Rotation(layout.Marker,
            layout.TensorCore ? "nvfp4" : "w6a8_int8", layout.Columns, layout.GroupSize);
        return new EncodedRows(layout, rotation);
    }

    private sealed class RotatedRows(IMatrixRows source, int group) : IMatrixRows
    {
        public int Rows => source.Rows;
        public int Columns => source.Columns;

        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
        {
            source.ReadRows(first, count, target, cancellation);
            Rotate(target, group, cancellation);
        }

        public void Dispose() => source.Dispose();
    }

    // The regular 4x4 Hadamard matrix is symmetric. Applying its normalized
    // Kronecker factors in place recovers the logical weights without a full
    // basis matrix, a second copy, or modifying the caller's activation.
    private static void Rotate(Span<float> data, int group, CancellationToken ct)
    {
        for (int first = 0; first < data.Length; first += group)
        {
            ct.ThrowIfCancellationRequested();
            for (int step = 1; step < group; step *= 4)
                for (int start = first; start < first + group; start += 4 * step)
                    for (int i = start; i < start + step; ++i)
                    {
                        float a = data[i], b = data[i + step], c = data[i + 2 * step], d = data[i + 3 * step];
                        float half = .5f * (a + b + c + d);
                        data[i] = half - d;
                        data[i + step] = half - c;
                        data[i + 2 * step] = half - b;
                        data[i + 3 * step] = half - a;
                    }
        }
    }

    private sealed class EncodedRows : IMatrixRows
    {
        private readonly CalibratedProjection _layout;
        private readonly int _rotation;
        private readonly float _global;
        private readonly SafeFileHandle _values, _scales;
        private readonly SafeFileHandle? _gain;

        internal EncodedRows(CalibratedProjection layout, int rotation)
        {
            _layout = layout;
            _rotation = rotation;
            if (layout.TensorCore) _global = BlockMatrixReader.Scalar(layout.Gain);
            _values = File.OpenHandle(layout.Values.File);
            try
            {
                _scales = layout.Scales.File == layout.Values.File ? _values : File.OpenHandle(layout.Scales.File);
                if (!layout.TensorCore)
                    _gain = layout.Gain.File == layout.Values.File ? _values :
                        layout.Gain.File == layout.Scales.File ? _scales : File.OpenHandle(layout.Gain.File);
            }
            catch
            {
                _values.Dispose();
                _scales?.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _values.Dispose();
            if (_scales != _values) _scales.Dispose();
            if (_gain != _values && _gain != _scales) _gain?.Dispose();
        }
        public int Rows => _layout.Rows;
        public int Columns => _layout.Columns;

        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
        {
            if (first < 0 || count < 0 || first > Rows - count || target.Length != (long)count * Columns)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (count == 0) return;
            int width = (int)_layout.Values.Dimensions[1];
            int grid = (int)_layout.Scales.Dimensions[1];
            int block = _layout.TensorCore ? 128 * grid : 0;
            int stride = width + grid + (_layout.TensorCore ? 0 : sizeof(float));
            int chunk = Math.Min(count, Math.Max(1, (PipelinePlanner.ConversionBufferBytes - block) / stride));
            var buffer = ArrayPool<byte>.Shared.Rent(checked(block + chunk * stride));
            try
            {
                int stop = first + count;
                while (first < stop)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int rows = Math.Min(stop - first, chunk);
                    if (_layout.TensorCore) rows = Math.Min(rows, 128 - (first & 127));
                    var values = buffer.AsSpan(0, rows * width);
                    TensorFile.ReadExactly(_values, values, checked(_layout.Values.Offset + (long)first * width));
                    var output = target[..(rows * Columns)];
                    var rest = buffer.AsSpan(values.Length);
                    if (_layout.TensorCore) FourBit(first, rows, values, rest[..block], rest[block..], grid, output);
                    else SixBit(first, rows, width, values, rest, grid, output, cancellation);
                    target = target[output.Length..];
                    first += rows;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        private void FourBit(int first, int rows, Span<byte> values, Span<byte> tile, Span<byte> scratch,
            int grid, Span<float> output)
        {
            TensorFile.ReadExactly(_scales, tile, checked(_layout.Scales.Offset + (long)(first & ~127) * grid));
            int groups = Columns / 16;
            var scales = scratch[..(rows * groups)];
            for (int i = 0; i < rows; ++i)
            {
                // cuBLAS scale tiles are [32,4,4] in memory, one tile per
                // 128 rows and four consecutive 16-value groups.
                int row = (first & 127) + i;
                int offset = (row & 31) * 16 + (row >> 5) * 4;
                for (int g = 0; g < groups; g += 4)
                    tile.Slice(offset + g * 128, Math.Min(4, groups - g)).CopyTo(scales[(i * groups + g)..]);
            }
            for (int i = 0; i < values.Length; ++i)
                values[i] = (byte)((values[i] >> 4) | (values[i] << 4));
            BlockMatrixReader.DecodeNvFp4(values, scales, _global, output);
        }

        private void SixBit(int first, int rows, int width, ReadOnlySpan<byte> values, Span<byte> scratch,
            int grid, Span<float> output, CancellationToken ct)
        {
            var scales = scratch[..(rows * grid)];
            var gain = scratch.Slice(scales.Length, rows * sizeof(float));
            TensorFile.ReadExactly(_scales, scales, checked(_layout.Scales.Offset + (long)first * grid));
            TensorFile.ReadExactly(_gain!, gain, checked(_layout.Gain.Offset + (long)first * sizeof(float)));
            for (int i = 0; i < rows; ++i)
            {
                ct.ThrowIfCancellationRequested();
                float channel = BinaryPrimitives.ReadSingleLittleEndian(gain[(i * sizeof(float))..]);
                if (!(channel > 0) || !float.IsFinite(channel * 127f * _rotation))
                    throw new InvalidDataException("Invalid channel gain.");
                var data = values.Slice(i * width, width);
                var high = data[(Columns / 2)..];
                for (int g = 0; g < grid; ++g)
                {
                    float scale = BlockMatrixReader.DecodeE4M3(scales[i * grid + g]);
                    if (!float.IsFinite(scale) || scale < 0) throw new InvalidDataException("Invalid group scale.");
                    for (int j = g * _layout.GroupSize; j < (g + 1) * _layout.GroupSize; ++j)
                    {
                        int lo = (data[j >> 1] >> ((j & 1) * 4)) & 15;
                        int hi = (high[j >> 2] >> ((j & 3) * 2)) & 3;
                        float q = MathF.Round(((lo | hi << 4) - 32) * scale);
                        output[i * Columns + j] = Math.Clamp(q, -127f, 127f) * channel;
                    }
                }
            }
            Rotate(output, _rotation, ct);
        }
    }
}
