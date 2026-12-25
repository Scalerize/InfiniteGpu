using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

/// <summary>A batch of contiguous expert matrices shares one random-access file handle.
/// An individually stored expert remains unopened until selected, including during backward.</summary>
public sealed class ExpertMatrixFile : IDisposable
{
    private readonly WeightSlice? _tensor;
    private readonly PhasedWeights? _phases;
    private readonly TensorShape? _deferred;
    private readonly GgmlType? _encoding;
    private readonly SafeFileHandle? _file;
    private readonly ExpertFiles? _files;
    private readonly long _matrixBytes;
    private bool _disposed;
    private readonly BlockMatrix? _affine;
    private readonly TensorShape? _channels;
    private readonly IWeights? _source;

    public ExpertMatrixFile(TensorShape physical, PhasedWeights phases) => (_deferred, _phases) = (physical, phases);

    public int Phase(int index) => _phases?.ExpertPart(_deferred!.Name, index) ?? WeightPhasePlan.Fixed;

    public void Visit(int index, CancellationToken ct) => _phases?.VisitExpert(_deferred!.Name, index, ct);

    public ExpertMatrixFile(TensorShape physical, IWeights tensors)
    {
        if (physical.Packing is not { Channels: true }) throw new InvalidDataException(TensorProgram.Incomplete);
        _tensor = tensors.Resolve(physical.Name);
        _channels = physical;
        _source = tensors;
    }
    private readonly int _matrices;

    public ExpertMatrixFile(BlockMatrix matrix, int matrices)
    {
        if (matrix.Packing == null || matrices <= 0 || matrix.Rows % matrices != 0)
            throw new InvalidDataException("Invalid affine expert stack.");
        _tensor = matrix.Values;
        _affine = matrix;
        _matrices = matrices;
    }

    public ExpertMatrixFile(WeightSlice tensor, GgmlType? encoding, ExpertFiles? files = null)
    {
        _tensor = tensor;
        _encoding = encoding;
        _files = files;
        if (tensor.Dimensions.Length == 2) return;
        if (tensor.Dimensions is not [var count, > 0, > 0] || count <= 0 ||
            tensor.Length <= 0 || tensor.Length % count != 0 || tensor.Offset < 0)
            throw new InvalidDataException("Invalid batched expert dimensions.");
        _matrixBytes = tensor.Length / count;
        _file = File.OpenHandle(tensor.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
    }

    /// <summary>The returned view references only the requested rows and cannot outlive this file.</summary>
    public IMatrixRows Open(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_phases != null) return _phases.Expert(_deferred!, index);
        if (_channels != null)
        {
            if (index != 0) throw new ArgumentOutOfRangeException(nameof(index));
            return new ChannelMatrixRows(_channels, _source!);
        }
        if (_affine != null) return new BlockMatrixReader(_affine.Select(index, _matrices));
        var slice = _tensor!;
        if (_file != null) slice = Select(slice, index, _matrixBytes);
        else if (index != 0) throw new ArgumentOutOfRangeException(nameof(index));
        var handle = _file ?? _files?.Borrow(slice.File);
        return slice.DType == "U8" && _encoding is { } format
            ? new GgufMatrixRows(slice, format, null, handle) : new DenseMatrixRows(slice, handle);
    }

    internal static WeightSlice Select(WeightSlice tensor, int index, long matrixBytes)
    {
        if (index < 0 || index >= tensor.Dimensions[0]) throw new ArgumentOutOfRangeException(nameof(index));
        return tensor with
        {
            Offset = checked(tensor.Offset + index * matrixBytes), Length = matrixBytes,
            Dimensions = [tensor.Dimensions[1], tensor.Dimensions[2]]
        };
    }

    public void Dispose()
    {
        _disposed = true;
        _file?.Dispose();
    }
}
