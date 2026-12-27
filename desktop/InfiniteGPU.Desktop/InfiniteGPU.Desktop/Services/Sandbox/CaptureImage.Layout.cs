using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services;

internal static partial class CaptureImage
{
    /// <summary>
    /// The MSI installs immutable code in Program Files. Verify the complete directory,
    /// including unexpected files that could shadow imports, before launching Python.
    /// Outside Program Files the child only sees a private verified read-only copy.
    /// </summary>
    internal static string OpenLayout(string index, string? copy, CancellationToken ct)
    {
        if (!IsLayout(index)) throw Damaged();
        using var proof = OpenVerified(index, 16L << 20, ct);
        var entries = ReadIndex(proof);
        string parent = Path.GetDirectoryName(index)!;
        if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) throw Damaged();
        var source = new DirectoryInfo(Path.Combine(parent, "Runtime"));
        var files = new List<(FileInfo File, string? Copy, long Bytes, string Digest)>(entries.Count);
        int remaining = 80_000;
        Visit(source, copy, 0);
        if (entries.Count != 0) throw Damaged();
        try
        {
            Parallel.ForEach(files, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, item =>
            {
                var file = item.Copy == null ? item.File : item.File.CopyTo(item.Copy, overwrite: false);
                using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                    item.Bytes >= 256 * 1024 ? 256 * 1024 : 4096, FileOptions.SequentialScan);
                if (input.Length != item.Bytes ||
                    !item.Digest.Equals(Convert.ToHexString(SHA256.HashData(input)), StringComparison.OrdinalIgnoreCase))
                    throw Damaged();
            });
        }
        catch (AggregateException)
        {
            ct.ThrowIfCancellationRequested();
            throw Damaged();
        }
        return Interpreter(copy ?? source.FullName);

        void Visit(DirectoryInfo directory, string? target, int depth)
        {
            if (depth > 48 || (directory.Attributes & FileAttributes.ReparsePoint) != 0) throw Damaged();
            if (target != null) Directory.CreateDirectory(target);
            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (--remaining < 0 || (child.Attributes & FileAttributes.ReparsePoint) != 0) throw Damaged();
                string? output = target == null ? null : Path.Combine(target, child.Name);
                if (child is DirectoryInfo folder)
                {
                    Visit(folder, output, depth + 1);
                    continue;
                }
                var file = (FileInfo)child;
                string name = Path.GetRelativePath(source.FullName, file.FullName).Replace('\\', '/');
                if (!entries.Remove(name, out var item) || item.Length != file.Length) throw Damaged();
                files.Add((file, output, item.Length, item.Digest));
            }
        }
    }

    private static Dictionary<string, (long Length, string Digest)> ReadIndex(Stream stream)
    {
        var entries = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        long remaining = 2L << 30;
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        while (reader.ReadLine() is { } line)
        {
            int end = line.IndexOf(' ', Math.Min(65, line.Length));
            if (line.Length is < 68 or > 1200 || line[64] != ' ' || end < 66 || end + 1 == line.Length ||
                !long.TryParse(line.AsSpan(65, end - 65), NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
                length > remaining || !entries.TryAdd(line[(end + 1)..], (length, line[..64])) || entries.Count > 80_000)
                throw Damaged();
            remaining -= length;
        }
        return entries;
    }
}
