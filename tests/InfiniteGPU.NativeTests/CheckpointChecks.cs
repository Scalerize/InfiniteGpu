using System.IO.Compression;
using InfiniteGPU.Compute.Models;

internal static class CheckpointChecks
{
    internal static void VerifyTorch(string directory)
    {
        int count = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.bin", SearchOption.AllDirectories))
        {
            var slices = TorchCheckpoint.Read(path, 32 << 20);
            using var file = File.OpenRead(path);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            var positions = new Dictionary<long, long>();
            foreach (var entry in zip.Entries.Where(e => e.FullName.Contains("/data/", StringComparison.Ordinal)))
            {
                using var record = entry.Open();
                if (record.ReadByte() == -1) continue;
                positions.Add(file.Position - 1, entry.Length);
            }
            if (slices.Any(s => !positions.TryGetValue(s.Offset, out var length) || length != s.Length))
                throw new InvalidDataException("A torch.save range differs from the original ZIP record.");
            Console.WriteLine($"{Path.GetRelativePath(directory, path)} {slices.Length} tensors {slices.Sum(s => s.Length)} bytes");
            count += slices.Length;
        }
        if (count == 0) throw new InvalidOperationException("No torch.save fixtures.");
    }
}
