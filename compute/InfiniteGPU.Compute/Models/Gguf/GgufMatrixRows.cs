using System.Buffers;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>One contiguous, quantized matrix. Only assigned bytes are accessible to the sandbox.
/// GGML scales live inside the blocks and are decoded directly into the caller's row tile.</summary>
public sealed class GgufMatrixRows : IBFloat16Rows, IMatrixVector
{
    private readonly SafeFileHandle _file;
    private readonly bool _ownsFile;
    private readonly long _offset;
    private readonly int _stride;
    private readonly GgmlType _encoding;
    private GgmlProjectionWorkspace? _workspace;
    private GgmlProjectionWorkspace.Stripe? _prepared;
    private int _calls;
    private long _bestDirect = long.MaxValue;
    internal int PreparedRows => _prepared?.Layout.Rows ?? 0;
    public int Rows { get; }
    public int Columns { get; }
    public bool SupportsBFloat16 => GgmlVector.Supports(_encoding);

    public GgufMatrixRows(WeightSlice tensor, GgmlType encoding, GgmlProjectionWorkspace? workspace = null)
        : this(tensor, encoding, workspace, null) { }

    internal GgufMatrixRows(WeightSlice tensor, GgmlType encoding, GgmlProjectionWorkspace? workspace, SafeFileHandle? file)
    {
        Columns = GgmlRows.Columns(tensor, encoding);
        _stride = (int)tensor.Dimensions[1];
        Rows = (int)tensor.Dimensions[0];
        _ownsFile = file == null;
        _file = file ?? File.OpenHandle(tensor.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        _offset = tensor.Offset;
        _encoding = encoding;
        if (GgmlTableLayout.Supports(encoding)) _workspace = workspace;
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
    {
        CheckRows(first, count, target.Length);
        Read(first, count, default, target, cancellation);
    }

    public void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken cancellation)
    {
        if (!SupportsBFloat16) throw new NotSupportedException("Direct BF16 decoding is unavailable.");
        CheckRows(first, count, target.Length);
        Read(first, count, default, default, cancellation, reduced: target);
    }

    private void CheckRows(int first, int count, int length)
    {
        if (first < 0 || count < 0 || first > Rows - count || length != (long)count * Columns)
            throw new ArgumentOutOfRangeException(nameof(count));
    }

    public bool TryMultiply(ReadOnlySpan<float> input, Span<float> output, CancellationToken cancellation)
    {
        if (!GgmlVector.Supports(_encoding)) return false;
        if (input.Length != Columns || output.Length != Rows || input.Overlaps(output))
            throw new ArgumentException("Incompatible quantized vector projection.");
        if (_workspace is not { } workspace)
            Read(0, Rows, input, output, cancellation);
        else
        {
            lock (workspace.Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                int first = PreparedRows;
                _prepared?.Project(input, output, cancellation);
                bool sample = first == 0 && ++_calls >= GgmlProjectionWorkspace.FirstSample;
                Read(first, Rows - first, input, output[first..], cancellation, sample);
                if (_calls >= GgmlProjectionWorkspace.WarmCalls && !_prepared.HasValue) _workspace = null;
            }
        }
        return true;
    }

    private void Read(int first, int count, ReadOnlySpan<float> vector, Span<float> target,
        CancellationToken cancellation, bool sample = false, Span<ushort> reduced = default)
    {
        if (count == 0) return;
        cancellation.ThrowIfCancellationRequested();
        int tile = Math.Min(Math.Max(1, PipelinePlanner.ConversionBufferBytes / _stride), count);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(checked(tile * _stride));
        try
        {
            for (int i = 0; i < count;)
            {
                cancellation.ThrowIfCancellationRequested();
                int n = Math.Min(tile, count - i);
                var input = buffer.AsSpan(0, n * _stride);
                TensorFile.ReadExactly(_file, input, checked(_offset + (long)(first + i) * _stride));
                if (!vector.IsEmpty)
                {
                    var result = target.Slice(i, n);
                    if (sample && i == 0)
                    {
                        long start = Stopwatch.GetTimestamp();
                        GgmlVector.Multiply(_encoding, input, vector, result);
                        _bestDirect = Math.Min(_bestDirect, Stopwatch.GetTimestamp() - start);
                        if (_calls == GgmlProjectionWorkspace.WarmCalls &&
                            _workspace!.WorthProbing(_encoding, n, Columns, _bestDirect))
                            _prepared = _workspace.Prepare(_encoding, input, vector, result, cancellation);
                    }
                    else GgmlVector.Multiply(_encoding, input, vector, result);
                }
                else if (!reduced.IsEmpty)
                    GgmlVector.UnpackBFloat16(_encoding, input, reduced.Slice(i * Columns, n * Columns));
                else
                {
                    var rows = target.Slice(i * Columns, n * Columns);
                    if (GgmlVector.Supports(_encoding)) GgmlVector.Unpack(_encoding, input, rows);
                    else GgmlQuantization.Unpack(_encoding, input, rows);
                }
                i += n;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public void Dispose()
    {
        _prepared = null;
        _workspace = null;
        if (_ownsFile) _file.Dispose();
    }
}
