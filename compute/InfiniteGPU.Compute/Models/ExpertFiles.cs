using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

/// <summary>Open a shard only on the first selected expert. Many named projections
/// can occupy the same physical file. The stage releases the readers before this set.</summary>
public sealed class ExpertFiles(int capacity) : IDisposable
{
    private readonly Dictionary<string, SafeFileHandle> _files = new(StringComparer.Ordinal);
    private bool _disposed;
    internal int Count => _files.Count;

    internal SafeFileHandle? Borrow(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_files.TryGetValue(path, out var file)) return file;
        if (_files.Count >= capacity) return null;
        return _files[path] = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var file in _files.Values) file.Dispose();
        _files.Clear();
    }
}
