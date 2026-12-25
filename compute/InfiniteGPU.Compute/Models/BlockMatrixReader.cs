using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics.X86;
using InfiniteGPU.Compute.Planning;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

/// <summary>Read contiguous quantized rows directly from the assigned slices, including cross-shard scales.</summary>
public sealed partial class BlockMatrixReader : IBFloat16Rows, IMatrixVector
{
    private readonly BlockMatrix _matrix;
    private readonly int _packedBytes, _factorBytes;
    private readonly SafeFileHandle _values;
    private readonly SafeFileHandle _scales;
    private readonly SafeFileHandle? _biases;
    private readonly float _global;
    public float? ActivationScale { get; }
    public ActivationQuantization? Activation { get; }
    internal static bool CanReduce(GroupedPacking? packing, int columns = 0) =>
        Avx2.IsSupported && (packing is not { } p || p.GroupSize % 16 == 0 && (!p.Scaled || columns % 16 == 0));
    public bool SupportsBFloat16 => CanReduce(_matrix.Packing, Columns);
    public int Rows => _matrix.Rows;
    public int Columns => _matrix.Columns;
    internal static int BatchSize(GroupedPacking? packing, int rows, int columns)
    {
        if (!CanReduce(packing, columns) || !Fma.IsSupported || packing is { Channels: true }) return 1;
        // A pair shares the integer expansion on either ISA. Larger affine batches
        // only paid off with wide accumulators and multiple output conversion tiles.
        return packing is { Floating: false } &&
            (!Wide || (long)rows * columns <= PipelinePlanner.ConversionBufferBytes / sizeof(float)) ? 2 : 4;
    }

    public int MaxBatch => BatchSize(_matrix.Packing, Rows, Columns);

    public BlockMatrixReader(BlockMatrix matrix)
    {
        _matrix = matrix;
        _packedBytes = matrix.RowBytes;
        _factorBytes = matrix.ScaleBytes;
        _global = matrix.GlobalScale == null ? 1 : Scalar(matrix.GlobalScale);
        if (matrix.Packing is { Scaled: true } format) Activation = Calibration(format, matrix.InputScale);
        else ActivationScale = matrix.InputScale == null ? null : Scalar(matrix.InputScale);
        _values = Open(matrix.Values);
        try
        {
            _scales = matrix.Values.File == matrix.Scales.File ? _values : Open(matrix.Scales);
            if (matrix.Biases is { } biases)
                _biases = biases.File == matrix.Values.File ? _values : biases.File == matrix.Scales.File ? _scales : Open(biases);
        }
        catch
        {
            if (_scales != _values) _scales?.Dispose();
            _values.Dispose();
            throw;
        }
    }

    private static SafeFileHandle Open(WeightSlice tensor) =>
        File.OpenHandle(tensor.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);

    internal static float Scalar(WeightSlice tensor)
    {
        using var file = Open(tensor);
        Span<byte> bytes = stackalloc byte[sizeof(float)];
        TensorFile.ReadExactly(file, bytes, tensor.Offset);
        float value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
        // The largest E2M1 value (6) and E4M3FN scale (448) must still have a finite product.
        if (!float.IsFinite(value) || value <= 0 || !float.IsFinite(value * (448f * 6f)))
            throw new InvalidDataException("Invalid quantization scale.");
        return value;
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
    {
        CheckRows(first, count, target.Length);
        Read(first, count, target, default, default, cancellation);
    }

    public void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken cancellation)
    {
        if (!SupportsBFloat16) throw new NotSupportedException("Direct BF16 decoding is unavailable.");
        CheckRows(first, count, target.Length);
        Read(first, count, default, target, default, cancellation);
    }

    public bool TryMultiply(ReadOnlySpan<float> input, Span<float> output, CancellationToken cancellation) =>
        TryMultiplyBatch(input, output, cancellation, Rows);

    // A row interval writes directly into each batch row, without a temporary
    // output tensor and without reading the packed values or scales twice.
    internal bool TryMultiplyBatch(ReadOnlySpan<float> input, Span<float> output, CancellationToken cancellation, int stride)
    {
        if (!SupportsBFloat16 || !Fma.IsSupported) return false;
        int batch = input.Length / Columns;
        if (batch < 1 || batch > BatchSize(_matrix.Packing, stride, Columns) ||
            input.Length != (long)batch * Columns || stride < Rows ||
            output.Length != (batch - 1L) * stride + Rows || input.Overlaps(output))
            throw new ArgumentException("Incompatible quantized vector projection.");
        Read(0, Rows, output, default, input, cancellation, stride);
        return true;
    }

    private void CheckRows(int first, int count, int length)
    {
        if (first < 0 || count < 0 || first > Rows - count || length != (long)count * Columns)
            throw new ArgumentOutOfRangeException(nameof(count));
    }

    private void Read(int first, int count, Span<float> target, Span<ushort> reduced,
        ReadOnlySpan<float> vector, CancellationToken cancellation, int outputStride = 0)
    {
        cancellation.ThrowIfCancellationRequested();
        if (count == 0) return;
        int stride = Stride;
        int chunk = Math.Min(count, Math.Max(1, PipelinePlanner.ConversionBufferBytes / stride));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(checked(chunk * stride));
        try
        {
            for (int i = 0; i < count;)
            {
                cancellation.ThrowIfCancellationRequested();
                int rows = Math.Min(chunk, count - i);
                ReadTile(first + i, rows, buffer);
                var tile = new Tile(this, buffer, rows, 0, rows);
                if (vector.Length > 2L * Columns)
                    DotMany(tile.Values, tile.Scales, tile.Biases, vector, target[i..], rows, outputStride);
                else if (vector.Length > Columns)
                    DotPairs(tile.Values, tile.Scales, tile.Biases, vector, target.Slice(i, rows), target.Slice(outputStride + i, rows));
                else if (!vector.IsEmpty)
                    DotRows(tile.Values, tile.Scales, tile.Biases, vector, target.Slice(i, rows));
                else DecodeTile(tile, i, rows, target, reduced);
                i += rows;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal int Stride => checked(_packedBytes + _factorBytes * (_biases == null ? 1 : 2));

    internal void ReadTile(int first, int rows, byte[] buffer)
    {
        var tile = new Tile(this, buffer, rows, 0, rows);
        TensorFile.ReadExactly(_values, tile.Values, checked(_matrix.Values.Offset + (long)first * _packedBytes));
        if (_matrix.Packing is { Scaled: true }) ReadGrid(first, rows, tile.Scales);
        else TensorFile.ReadExactly(_scales, tile.Scales, checked(_matrix.Scales.Offset + (long)first * _factorBytes));
        if (_biases != null)
            TensorFile.ReadExactly(_biases, tile.Biases, checked(_matrix.Biases!.Offset + (long)first * _factorBytes));
    }

    private void DecodeTile(Tile tile, int first, int rows, Span<float> target, Span<ushort> reduced)
    {
        if (_matrix.Packing is { Scaled: true } bytes)
            ByteTile(bytes, tile, first, rows, target, reduced);
        else if (_matrix.Packing is { Floating: false } packing)
            AffineTile(packing, tile.Values, tile.Scales, tile.Biases, first, rows, target, reduced);
        else if (!reduced.IsEmpty)
        {
            var sink = new Reduced(reduced.Slice(first * Columns, rows * Columns));
            Decode(_matrix.Encoding, tile.Values, tile.Scales, _global, ref sink);
        }
        else
        {
            var output = target.Slice(first * Columns, rows * Columns);
            if (_matrix.Encoding == BlockEncoding.NvFp4) DecodeNvFp4(tile.Values, tile.Scales, _global, output);
            else if (_matrix.Encoding == BlockEncoding.MxFp4) DecodeMxFp4(tile.Values, tile.Scales, output);
            else DecodeMxFp8(tile.Values, tile.Scales, output);
        }
    }

    // E2M1 is represented in half units, so a lane shuffle decodes all sixteen signed values.
    internal static ReadOnlySpan<sbyte> HalfUnits => [0, 1, 2, 3, 4, 6, 8, 12, 0, -1, -2, -3, -4, -6, -8, -12];
    private static readonly float[] E4M3 = Enumerable.Range(0, 256).Select(DecodeE4M3).ToArray();

    internal static void ReadE4M3(ReadOnlySpan<byte> source, Span<float> target)
    {
        for (int i = 0; i < source.Length; i++)
        {
            float value = E4M3[source[i]];
            if (!float.IsFinite(value)) throw new InvalidDataException("Invalid E4M3 weight.");
            target[i] = value;
        }
    }

    internal static float DecodeE4M3(int code)
    {
        int value = code & 127, exponent = value >> 3;
        float magnitude = value == 127 ? float.NaN :
            exponent == 0 ? value / 512f : MathF.ScaleB(8 + (value & 7), exponent - 10);
        return (code & 128) == 0 ? magnitude : -magnitude;
    }

    internal static void DecodeNvFp4(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, float global, Span<float> target)
    {
        if (values.Length != scales.Length * 8L || target.Length != scales.Length * 16L)
            throw new InvalidDataException("Invalid NVFP4 tile.");
        if (Avx2.IsSupported)
        {
            var sink = new Decoded(target);
            Decode(BlockEncoding.NvFp4, values, scales, global, ref sink);
            return;
        }
        for (int i = 0; i < scales.Length; i++)
        {
            int code = scales[i];
            if (code >= 127) throw new InvalidDataException("Invalid E4M3 scale.");
            float half = E4M3[code] * global * 0.5f;
            for (int k = 0; k < 8; k++)
            {
                byte value = values[8 * i + k];
                target[16 * i + 2 * k] = HalfUnits[value & 15] * half;
                target[16 * i + 2 * k + 1] = HalfUnits[value >> 4] * half;
            }
        }
    }

    internal static void DecodeMxFp4(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, Span<float> target)
    {
        if (values.Length != scales.Length * 16L || target.Length != scales.Length * 32L)
            throw new InvalidDataException("Invalid MXFP4 tile.");
        if (Avx2.IsSupported)
        {
            var sink = new Decoded(target);
            Decode(BlockEncoding.MxFp4, values, scales, 1, ref sink);
            return;
        }
        for (int i = 0; i < scales.Length; i++)
        {
            float half = ExponentScale(scales[i]) * 0.5f;
            for (int j = 16 * i; j < 16 * (i + 1); j++)
            {
                float low = HalfUnits[values[j] & 15] * half;
                float high = HalfUnits[values[j] >> 4] * half;
                if (!float.IsFinite(low) || !float.IsFinite(high)) throw new InvalidDataException("Invalid E2M1 weight.");
                target[2 * j] = low;
                target[2 * j + 1] = high;
            }
        }
    }

    private static float ExponentScale(int scale)
    {
        if (scale == 255) throw new InvalidDataException("Invalid E8M0 scale.");
        return BitConverter.Int32BitsToSingle(scale == 0 ? 1 << 22 : scale << 23);
    }

    internal static void DecodeMxFp8(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, Span<float> target)
    {
        if (values.Length != scales.Length * 32L || target.Length != values.Length)
            throw new InvalidDataException("Invalid MXFP8 tile.");
        if (Avx2.IsSupported)
        {
            var sink = new Decoded(target);
            Decode(BlockEncoding.MxFp8, values, scales, 1, ref sink);
            return;
        }
        for (int i = 0; i < scales.Length; i++)
        {
            if (scales[i] == 255) throw new InvalidDataException("Invalid E8M0 scale.");
            float factor = MathF.ScaleB(1f, scales[i] - 127);
            for (int k = 32 * i; k < 32 * (i + 1); k++)
            {
                float value = E4M3[values[k]] * factor;
                if (!float.IsFinite(value)) throw new InvalidDataException("Invalid E4M3 weight.");
                target[k] = value;
            }
        }
    }

    public void Dispose()
    {
        if (_biases != _values && _biases != _scales) _biases?.Dispose();
        if (_scales != _values) _scales.Dispose();
        _values.Dispose();
    }
}
