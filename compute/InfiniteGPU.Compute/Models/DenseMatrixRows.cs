using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

/// <summary>A frozen, random-access projection. Row reads never map the whole shard into a private
/// address range. Short values are widened backwards in the caller's single precision tile.</summary>
public sealed class DenseMatrixRows : IBFloat16Rows
{
    private readonly WeightSlice _slice;
    private readonly SafeFileHandle _file;
    private readonly bool _ownsFile;
    private readonly int _elementSize;
    public int Rows { get; }
    public int Columns { get; }
    public bool SupportsBFloat16 => _slice.DType == "BF16";

    public DenseMatrixRows(WeightSlice slice) : this(slice, null) { }

    internal DenseMatrixRows(WeightSlice slice, SafeFileHandle? file)
    {
        if (slice.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue])
            throw new InvalidDataException("A streamed projection must be a matrix.");
        Rows = (int)slice.Dimensions[0];
        Columns = (int)slice.Dimensions[1];
        _slice = slice;
        _elementSize = slice.DType switch
        {
            "F32" => sizeof(float), "BF16" or "F16" => sizeof(ushort),
            _ => throw new NotSupportedException("Unsupported dense projection encoding.")
        };
        if (slice.Length != checked((long)Rows * Columns * _elementSize) || slice.Offset < 0)
            throw new InvalidDataException("Invalid streamed matrix length.");
        _ownsFile = file == null;
        _file = file ?? File.OpenHandle(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
    {
        var input = MemoryMarshal.AsBytes(target)[..checked(target.Length * _elementSize)];
        Read(first, count, input, cancellation);
        if (_elementSize == sizeof(float)) return;
        HalfPrecisionRows.Expand(target, SupportsBFloat16);
    }

    public void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken cancellation)
    {
        if (!SupportsBFloat16) throw new NotSupportedException("The stored values are not BF16.");
        Read(first, count, MemoryMarshal.AsBytes(target), cancellation);
    }

    private void Read(int first, int count, Span<byte> target, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (first < 0 || count < 0 || first > Rows - count || target.Length != checked((long)count * Columns * _elementSize))
            throw new ArgumentOutOfRangeException(nameof(count));
        TensorFile.ReadExactly(_file, target, checked(_slice.Offset + (long)first * Columns * _elementSize));
    }

    public void Dispose()
    {
        if (_ownsFile) _file.Dispose();
    }
}

public static class TensorFile
{
    public static void ReadExactly(SafeFileHandle file, Span<byte> destination, long position)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(file, destination, position);
            if (read == 0) throw new EndOfStreamException("Truncated model tensor.");
            destination = destination[read..];
            position += read;
        }
    }
}
