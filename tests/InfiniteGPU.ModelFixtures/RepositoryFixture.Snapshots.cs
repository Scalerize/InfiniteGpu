using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;

internal sealed partial class RepositoryFixture
{
    internal sealed record Snapshot(string Repository, string Revision, string Directory, Func<string, bool>? Include = null)
    {
        internal string? Tag { get; init; }
        internal string[]? Tags { get; init; }
    }

    private sealed record Sibling(string Rfilename, long Size);
    private sealed record Manifest(string Sha, Sibling[] Siblings)
    {
        [JsonPropertyName("pipeline_tag"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Tag { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? Tags { get; init; }
    }

    private readonly Dictionary<string, Manifest> _manifests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileInfo> _blobs = new(StringComparer.Ordinal);
    internal int Requests => _requests;

    internal string LocalPath(string resource) =>
        _blobs.TryGetValue('/' + resource, out var file) ? file.FullName : throw new FileNotFoundException(resource);

    private Dictionary<string, FileInfo> Register(Snapshot source)
    {
        if (!HubRevision.ValidName(source.Repository) || !HubRevision.ValidCommit(source.Revision))
            throw new ArgumentException("Expected a pinned repository.");
        var root = new DirectoryInfo(source.Directory);
        var files = root.EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
        }).Where(f => !f.Name.EndsWith(".chunk", StringComparison.Ordinal) && !f.Name.EndsWith(".ranges", StringComparison.Ordinal))
            .Where(f => source.Include == null || source.Include(f.Name))
            .ToDictionary(f => Path.GetRelativePath(root.FullName, f.FullName).Replace('\\', '/'), StringComparer.Ordinal);
        string prefix = $"/{source.Repository}/resolve/{source.Revision}/";
        foreach (var (name, file) in files) _blobs.Add(prefix + name, file);
        var entries = files.Select(f => new Sibling(f.Key, f.Value.Length)).ToArray();
        _manifests.Add($"/api/models/{source.Repository}/revision/{source.Revision}",
            new(source.Revision, entries) { Tag = source.Tag, Tags = source.Tags });
        return files;
    }

    /// <summary>Stream only the requested interval without allocating the whole HTTP range.</summary>
    private sealed class FileSegment(FileStream file, long start, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = RandomAccess.Read(file.SafeFileHandle, buffer[..Count(buffer.Length)], start + _position);
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int read = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer[..Count(buffer.Length)], start + _position, ct);
            _position += read;
            return read;
        }

        private int Count(int requested) => (int)Math.Min(requested, length - _position);

        protected override void Dispose(bool disposing)
        {
            if (disposing) file.Dispose();
            base.Dispose(disposing);
        }
    }
}
