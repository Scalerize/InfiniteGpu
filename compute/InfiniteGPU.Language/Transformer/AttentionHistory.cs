using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Microsoft.Win32.SafeHandles;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>All layers of a sequence share one private file. Group by time page, then by
/// layer, so a short input never writes through a gap the size of the full context.</summary>
internal sealed class AttentionHistory : IDisposable
{
    internal readonly record struct Region(int GlobalBefore, int LocalBefore, int Capacity);

    private readonly AttentionLayout _layout;
    private readonly Workload _job;
    private readonly string _directory;
    private readonly AttentionWorkspace _workspace;
    private readonly int _localCapacity;
    private readonly int _window;
    private readonly int _stride;
    private readonly long _limit;
    private SafeFileHandle? _file;
    private int _global;
    private int _local;

    internal AttentionHistory(TransformerShape model, Workload job, LayerRange layers, string directory,
        AttentionWorkspace workspace)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(job.AttentionPageTokens);
        _job = job;
        _directory = directory;
        _workspace = workspace;
        _layout = AttentionLayout.For(model, layers);
        _localCapacity = AttentionLayout.LocalCapacity(model, job);
        _window = model.Latent?.Loop?.Window ?? model.SlidingWindow;
        _stride = checked(2 * model.KeyValueWidth * job.WeightBytes);
        _limit = _layout.HistoryBytes(model, job);
    }

    public AttentionPages Reserve(int window)
    {
        bool local = window > 0;
        if (local ? window != _window || _local >= _layout.Local : _global >= _layout.Global)
            throw new InvalidDataException("Attention history exceeds its disk reservation.");
        var region = new Region(_global, _local, local ? _localCapacity : _job.ContextTokens);
        if (local) ++_local;
        else ++_global;
        return new(this, _workspace, region, window, _job.AttentionPageTokens, _job.ContextTokens);
    }

    private SafeFileHandle FileHandle => _file ??= File.OpenHandle(Path.Combine(_directory, Path.GetRandomFileName()),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose | FileOptions.RandomAccess,
        preallocationSize: _limit);

    internal void Transfer(Region region, int position, Tensor page, bool write)
    {
        int rows = checked((int)page.size(0));
        if (position < 0 || rows < 1 || rows > region.Capacity || !page.is_contiguous() ||
            page.bytes.Length != checked(rows * _stride))
            throw new InvalidDataException("Invalid attention history page.");
        int index = position % region.Capacity;
        var bytes = page.bytes;
        while (rows > 0)
        {
            int pageStart = index / _job.AttentionPageTokens * _job.AttentionPageTokens;
            int first = Math.Min(region.Capacity - index, _job.AttentionPageTokens - (index - pageStart));
            int take = Math.Min(first, rows);
            long start = Offset(region, pageStart, index - pageStart);
            int length = checked(take * _stride);
            if (start < 0 || start > _limit - length)
                throw new InvalidDataException("Attention history exceeds its disk reservation.");
            if (write) RandomAccess.Write(FileHandle, bytes[..length], start);
            else TensorFile.ReadExactly(FileHandle, bytes[..length], start);
            bytes = bytes[length..];
            rows -= take;
            index = (index + take) % region.Capacity;
        }
    }

    private long Offset(Region region, int pageStart, int within)
    {
        checked
        {
            long previous = (long)_layout.Global * pageStart + (long)_layout.Local * Math.Min(pageStart, _localCapacity);
            long globalRows = Math.Min(_job.AttentionPageTokens, _job.ContextTokens - pageStart);
            long localRows = Math.Clamp(_localCapacity - pageStart, 0, _job.AttentionPageTokens);
            long earlierLayers = region.GlobalBefore * globalRows + region.LocalBefore * localRows;
            return (previous + earlierLayers + within) * _stride;
        }
    }

    public void Dispose() => _file?.Dispose();
}
