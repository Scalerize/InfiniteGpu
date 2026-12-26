using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

/// <summary>Each row of this reader contributes one input channel to every output.
/// The projection consumes contiguous input tiles instead of transposing the file.</summary>
public sealed partial class ChannelMatrixRows : IMatrixRows, IMatrixVector
{
    private readonly Dictionary<string, SafeFileHandle> _files = new(StringComparer.Ordinal);
    private readonly record struct Source(SafeFileHandle File, long Start, int Stride)
    {
        internal void Read(int first, Span<byte> data) =>
            TensorFile.ReadExactly(File, data, checked(Start + (long)first * Stride));
    }

    private readonly Source _codes;
    private readonly Source _scales;
    private readonly Source _zeros;
    private readonly Source? _groups;
    private readonly GroupedPacking _format;
    private readonly int _groupCount;
    public bool Transposed => true;
    public int Rows { get; }
    public int Columns { get; }

    public ChannelMatrixRows(TensorShape physical, IWeights tensors)
    {
        if (physical.Packing is not { Channels: true } format) throw new InvalidDataException(TensorProgram.Incomplete);
        var (outputs, inputs) = format.LogicalDimensions(physical);
        Rows = checked((int)inputs);
        Columns = checked((int)outputs);
        _format = format;
        _groupCount = checked((int)format.ChannelGroups(Rows));
        var parameters = format.Parameters(physical).ToArray();
        try
        {
            _codes = Open(physical);
            _scales = Open(parameters[0]);
            _zeros = Open(parameters[1]);
            if (format.Indexed) _groups = Open(parameters[2]);
        }
        catch
        {
            Dispose();
            throw;
        }

        Source Open(TensorShape expected)
        {
            var tensor = tensors.Resolve(expected.Name);
            tensor.Validate(expected);
            if (!_files.TryGetValue(tensor.File, out var file))
            {
                file = File.OpenHandle(tensor.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
                _files.Add(tensor.File, file);
            }
            return new(file, tensor.Offset, checked((int)(tensor.Length / tensor.Dimensions[0])));
        }
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
    {
        if (first < 0 || count < 0 || first > Rows - count || target.Length != (long)count * Columns)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count != 0) Read(first, count, target, default, cancellation);
    }

    /// <summary>Accumulate each group directly from its integer codes. Apply the per-output
    /// scales once at the group boundary, keeping just one output-length scratch vector.</summary>
    public bool TryMultiply(ReadOnlySpan<float> input, Span<float> output, CancellationToken cancellation)
    {
        if (input.Length != Rows || output.Length != Columns || input.Overlaps(output))
            throw new ArgumentException("Incompatible input-channel projection.");
        if (!Vector.IsHardwareAccelerated) return false;
        output.Clear();
        Read(0, Rows, output, input, cancellation);
        return true;
    }

    private void Read(int first, int count, Span<float> target, ReadOnlySpan<float> input, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var (tile, bytes) = ChannelTile.For(_format, count, Columns, !input.IsEmpty);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            for (int i = 0; i < count; i += tile)
            {
                int n = Math.Min(tile, count - i);
                ReadTile(first + i, n, input.IsEmpty ? target.Slice(i * Columns, n * Columns) : target,
                    input.IsEmpty ? default : input.Slice(i, n), buffer, cancellation);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private bool Awq => _format.Order == PackingOrder.AwqGemm;

    // Decoder stages are often short-lived. Optimize the per-row loops before the first layer.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReadTile(int first, int count, Span<float> output, ReadOnlySpan<float> input,
        Span<byte> buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Span<float> scales = MemoryMarshal.Cast<byte, float>(buffer[..(4 * Columns)]);
        Span<float> zeros = MemoryMarshal.Cast<byte, float>(buffer.Slice(4 * Columns, 4 * Columns));
        buffer = buffer[(8 * Columns)..];
        Span<float> accumulated = default;
        if (!input.IsEmpty)
        {
            accumulated = MemoryMarshal.Cast<byte, float>(buffer[..(4 * Columns)]);
            buffer = buffer[(4 * Columns)..];
        }
        Span<int> indices = default, order = default;
        if (_groups is { } groups)
        {
            groups.Read(first, buffer[..(count * 4)]);
            indices = MemoryMarshal.Cast<byte, int>(buffer[..(count * 4)]);
            if (!Ordered(indices))
            {
                // Act-order checkpoints can refer to an arbitrary group at each input.
                // Reorder only the row indexes so every scale and zero vector is read once per tile.
                order = MemoryMarshal.Cast<byte, int>(buffer.Slice(count * 4, count * 4));
                for (int i = 0; i < count; i++) order[i] = i;
                indices.Sort(order);
            }
            buffer = buffer[(count * 8)..];
        }
        int bits = _format.Bits;
        int offset = Awq ? first : (int)(first * (long)bits / 32);
        int end = Awq ? first + count : (int)(((long)(first + count) * bits + 31) / 32);
        var packed = buffer[..checked((end - offset) * _codes.Stride)];
        _codes.Read(offset, packed);
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(packed);
        int active = -1;
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int local = order.IsEmpty ? i : order[i];
            int group = indices.IsEmpty ? (first + local) / _format.GroupSize : indices[i];
            if (group != active || group < 0)
            {
                if ((uint)group >= (uint)_groupCount) throw new InvalidDataException("Invalid quantization group index.");
                if (!input.IsEmpty)
                {
                    if (active >= 0) FinishGroup(accumulated, scales, output);
                    accumulated.Clear();
                }
                ReadParameters(group, scales, zeros);
                active = group;
            }
            var row = input.IsEmpty ? output.Slice(local * Columns, Columns) : accumulated;
            float factor = input.IsEmpty ? 0 : input[local];
            var multipliers = input.IsEmpty ? scales : default;
            if (Awq)
                DecodeAwq(words.Slice(local * (Columns / 8), Columns / 8), multipliers, zeros, row, factor);
            else
            {
                long bit = (first + local) * (long)bits;
                DecodeGptq(words[checked(((int)(bit / 32) - offset) * Columns)..], (int)(bit % 32), bits, multipliers, zeros, row, factor);
            }
        }
        if (!input.IsEmpty) FinishGroup(accumulated, scales, output);
    }

    private static bool Ordered(ReadOnlySpan<int> values)
    {
        for (int i = 1; i < values.Length; i++)
            if (values[i - 1] > values[i]) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReadParameters(int group, Span<float> scales, Span<float> zeros)
    {
        var sb = MemoryMarshal.AsBytes(scales)[.._scales.Stride];
        var zb = MemoryMarshal.AsBytes(zeros)[.._zeros.Stride];
        _scales.Read(group, sb);
        _zeros.Read(group, zb);
        int increment = _format.IncrementZero ? 1 : 0;
        int bits = _format.Bits, mask = (1 << bits) - 1;
        int width = _scales.Stride / Columns;
        // Expand in reverse so a packed coefficient never overwrites an unread byte.
        for (int j = Columns - 1; j >= 0; j--)
        {
            float scale = BlockMatrixReader.Coefficient(_format.ScaleType, sb, j * width);
            if (!float.IsFinite(scale * (mask + increment))) throw new InvalidDataException("Invalid projection scale.");
            scales[j] = scale;
            int k = Awq ? AwqOffset(j) : j;
            long bit = (long)k * bits;
            int index = (int)(bit >> 3), shift = (int)(bit & 7);
            int raw = zb[index];
            if (shift + bits > 8) raw |= zb[index + 1] << 8;
            zeros[j] = ((raw >> shift) & mask) + increment;
        }
    }

    public void Dispose()
    {
        foreach (var file in _files.Values) file.Dispose();
        _files.Clear();
    }
}
