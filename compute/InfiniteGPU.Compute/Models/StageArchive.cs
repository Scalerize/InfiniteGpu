using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>A compact, private SafeTensors file for one worker. Only complete archives survive disposal.</summary>
internal sealed class StageArchive : IAsyncDisposable
{
    private readonly Dictionary<string, long> _offsets;
    private bool _complete;
    internal FileStream Stream { get; }
    internal long Bytes { get; }

    private StageArchive(FileStream stream, Dictionary<string, long> offsets, long bytes)
    {
        Stream = stream;
        _offsets = offsets;
        Bytes = bytes;
    }

    internal const int ConversionTile = PipelinePlanner.ConversionBufferBytes / 2;

    internal static bool NeedsScratch(WeightSlice weight) =>
        weight.SourceLayout?.Kernel == true && weight.Dimensions.Length > 2 && weight.Length > ConversionTile;

    internal static async Task<StageArchive> CreateAsync(string directory, IReadOnlyList<WeightSlice> weights,
        long memory, CancellationToken ct, Action<long>? reserve = null, bool phase = false)
    {
        ct.ThrowIfCancellationRequested();
        var header = SafeTensorWriter.Header(weights);
        if (header.Length > memory) throw new InvalidDataException("Stage header exceeds the worker memory budget.");
        var offsets = new Dictionary<string, long>(weights.Count, StringComparer.Ordinal);
        long total = header.Length;
        foreach (var slice in weights)
        {
            offsets.Add(slice.Name, total);
            total = checked(total + slice.Length);
        }
        reserve?.Invoke(total);
        ct.ThrowIfCancellationRequested();
        var file = new FileStream(Path.Combine(directory, phase ? WeightPhasePlan.FileName : "model.safetensors"),
            new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Share = FileShare.None, PreallocationSize = total,
            Access = weights.Any(NeedsScratch) ? FileAccess.ReadWrite : FileAccess.Write,
            BufferSize = 1, Options = FileOptions.Asynchronous
        });
        var archive = new StageArchive(file, offsets, total);
        try
        {
            await file.WriteAsync(header, ct);
            return archive;
        }
        catch
        {
            await archive.DisposeAsync();
            throw;
        }
    }

    // Cache hits and network ranges fill disjoint regions without sharing a stream cursor.
    internal long Offset(string name) => _offsets[name];
    internal ValueTask WriteAsync(string name, long position, ReadOnlyMemory<byte> data, CancellationToken ct) =>
        RandomAccess.WriteAsync(Stream.SafeFileHandle, data, checked(_offsets[name] + position), ct);

    internal void Complete()
    {
        if (Stream.Length != Bytes) throw new InvalidDataException("Incomplete weight archive.");
        _complete = true;
    }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        if (!_complete) File.Delete(Stream.Name);
    }
}
