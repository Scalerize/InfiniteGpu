using System.Buffers;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Compute.Storage;

public static partial class AdapterArchive
{
    /// <summary>A local checkpoint remains open read-only between the integrity check and
    /// the last range read. Repartitioning does not retain source or destination snapshots.</summary>
    public sealed class FilePart : IAsyncDisposable
    {
        internal AdapterCheckpoint Layout { get; }
        internal FileStream Stream { get; }

        private FilePart(AdapterCheckpoint layout, FileStream stream) => (Layout, Stream) = (layout, stream);

        public static async Task<FilePart> OpenAsync(string path, StageDefinition definition, string sha256,
            CancellationToken ct)
        {
            if (definition.Layers.Slice != null || definition.Layers.Section != null)
                throw new InvalidDataException("A saved checkpoint must contain whole layers.");
            var layout = new AdapterCheckpoint(definition);
            if (sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Invalid checkpoint file.");
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
            try
            {
                if (file.Length != layout.Length) throw new InvalidDataException("Unexpected checkpoint size.");
                layout.ReadHeader(file);
                file.Position = 0;
                var hash = await SHA256.HashDataAsync(file, ct);
                if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(sha256)))
                    throw new InvalidDataException("Checkpoint integrity check failed.");
                return new(layout, file);
            }
            catch
            {
                await file.DisposeAsync();
                throw;
            }
        }

        public ValueTask DisposeAsync() => Stream.DisposeAsync();
    }

    public static async Task SelectToAsync(StageDefinition stage, IReadOnlyList<FilePart> files,
        Stream output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = new AdapterCheckpoint(stage);
        if (target.Matrices.IsEmpty)
        {
            await output.WriteAsync(target.HeaderMemory, ct);
            return;
        }
        var selection = AdapterSelection.For(stage, target);
        var owners = new FilePart[stage.Layers.Count];
        int next = stage.Layers.Start;
        foreach (var file in files)
        {
            var layers = file.Layout.Layers;
            int first = Math.Max(layers.Start, stage.Layers.Start);
            int end = Math.Min(layers.End, stage.Layers.End);
            if (end <= first) continue;
            if (first != next) throw new InvalidDataException("Invalid local checkpoint ranges.");
            Array.Fill(owners, file, first - stage.Layers.Start, end - first);
            next = end;
        }
        if (next != stage.Layers.End) throw new InvalidDataException("Missing local adapter layers.");
        await output.WriteAsync(target.HeaderMemory, ct);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            foreach (var block in target.FileBlocks)
            {
                var file = owners[block.Layer - stage.Layers.Start];
                var source = file.Layout.GetBlock(block.Layer);
                if (selection != null)
                {
                    // FilePart already authenticated the complete file under the
                    // same read lock. Skip the discarded rows without reading them.
                    foreach (var part in selection.Parts(source))
                    {
                        file.Stream.Position = checked(source.Offset + part.Start);
                        await AdapterCheckpoint.TransferBlockAsync(file.Stream, output, part.Length, buffer, null, null, ct);
                    }
                    continue;
                }
                if (source.Length != block.Length) throw new InvalidDataException("Adapter layer sizes disagree.");
                if (file.Stream.Position != source.Offset) file.Stream.Position = source.Offset;
                await AdapterCheckpoint.TransferBlockAsync(file.Stream, output, block.Length, buffer, null, null, ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
