namespace InfiniteGPU.Compute.Models;

/// <summary>Reads headers, never deserializes Python code, and never opens a path supplied by a remote peer.</summary>
public sealed partial class SafeTensorArchive : IWeights
{
    internal const int MaxHeaderBytes = SafeTensorReader.MaxHeaderBytes;
    private readonly Dictionary<string, WeightSlice> _index = new(StringComparer.Ordinal);

    public static bool IsShardName(string name) => SafeTensorReader.IsShardName(name);

    public IReadOnlyCollection<WeightSlice> Tensors => _index.Values;
    public bool Contains(string name) => _index.ContainsKey(name);

    private SafeTensorArchive() { }

    internal static SafeTensorArchive ReadPhase(string directory, TensorShape[] expected)
    {
        var archive = new SafeTensorArchive();
        string path = Path.Combine(directory, WeightPhasePlan.FileName);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A weight phase must be a regular file.");
        archive.LoadShard(path, MaxHeaderBytes);
        if (archive._index.Count != expected.Length) throw new InvalidDataException("Incomplete weight phase.");
        foreach (var shape in expected)
            archive.Resolve(shape.Name).Validate(shape);
        return archive;
    }

    /// <summary>A read-only subset of the validated index. No files are opened and no
    /// tensor data is copied. A later lookup outside this subset fails as a missing key.</summary>
    public SafeTensorArchive Select(Predicate<string> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        var result = new SafeTensorArchive();
        foreach (var (name, tensor) in _index)
            if (include(name)) result._index.Add(name, tensor);
        return result;
    }

    public SafeTensorArchive(string directory, int maxHeaderBytes = MaxHeaderBytes, int maxFiles = 8192)
    {
        directory = Path.GetFullPath(directory);
        SafeTensorReader.ReadDirectory(_index, directory, maxHeaderBytes, maxFiles);
        JoinedProjections.ExpandLocal(_index, directory, maxHeaderBytes);
    }

    public WeightSlice Resolve(string name) => _index.TryGetValue(name, out var value)
        ? value : throw new InvalidDataException($"Missing model tensor {name}.");

    private void LoadShard(string path, int maxHeaderBytes) => ReadShard(_index, path, maxHeaderBytes);

    internal static long ReadShard(Dictionary<string, WeightSlice> index, string path, int maxHeaderBytes) =>
        SafeTensorReader.ReadShard(index, path, maxHeaderBytes);

    public static IReadOnlyDictionary<string, WeightSlice> IndexBuffer(ReadOnlySpan<byte> bytes) =>
        SafeTensorReader.IndexBuffer(bytes);

    internal static void ParseHeader(Dictionary<string, WeightSlice> result, string path, byte[] metadata, long length) =>
        SafeTensorReader.ParseHeader(result, path, metadata, length);
}
