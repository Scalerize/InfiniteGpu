using InfiniteGPU.Compute.Models;

internal static partial class AxialImageChecks
{
    private static async Task TransposedStorageAsync(DirectoryInfo path, string folder, WeightSlice[] raw, CancellationToken ct)
    {
        string destination = path.CreateSubdirectory("permuted").FullName;
        string file = Path.Combine(destination, "pytorch_model.bin");
        File.Copy(Path.Combine(folder, "config.json"), Path.Combine(destination, "config.json"));
        var entries = raw.Select(Transpose).ToArray();
        int stem = Array.FindIndex(raw, t => t.Name == "conv_stem.weight");
        foreach (long[] bad in new long[][]
                 {
                     [1, 8, 24, 72], [1, 8, 73, 24], [0, 8, 72, 24], [-1, 8, 72, 24], [1, 8, 72], [27, 9, 3, 0]
                 })
        {
            SpatialTensorArchive.Write(file, [entries[stem] with { Strides = bad }]);
            Reject(() => TorchCheckpoint.Read(file, SafeTensorArchive.MaxHeaderBytes));
        }
        SpatialTensorArchive.Write(file, entries);
        var weights = TorchCheckpoint.Read(file, SafeTensorArchive.MaxHeaderBytes);
        Require(weights.Length == raw.Length && weights.Count(t => t.SourceLayout?.Kernel == true) > 3,
            "The state dictionary lost its transposed views.");
        foreach (var t in weights)
        {
            var original = raw.Single(w => w.Name == t.Name);
            Require(t.Dimensions.SequenceEqual(original.Dimensions) && RepositoryFixture.ReadDigest(original)
                .SequenceEqual(RepositoryFixture.ReadDigest(t)), "A logical view changed its reference bytes.");
        }
        await TransferAudit.VerifyAsync(destination, 3, [], ct);
    }

    private static SpatialTensorArchive.Entry Transpose(WeightSlice t)
    {
        var bytes = new byte[checked((int)t.Length)];
        using var source = File.OpenRead(t.File);
        source.Position = t.Offset;
        source.ReadExactly(bytes);
        if (t.Dimensions is [var rows, var columns])
            return new(t, Rearrange(rows, columns, 1), [1, rows]);
        if (t.Dimensions is [var outputs, var inputs, var height, var width])
            return new(t, Rearrange(outputs, inputs, height * width), [1, outputs, width * outputs * inputs, outputs * inputs]);
        return new(t, bytes);

        byte[] Rearrange(long channels, long depth, long area)
        {
            var result = new byte[bytes.Length];
            int position = 0;
            for (int p = 0; p < area; ++p)
            for (int d = 0; d < depth; ++d)
            for (int c = 0; c < channels; ++c)
            {
                int offset = checked((int)(((c * depth + d) * area + p) * sizeof(float)));
                bytes.AsSpan(offset, sizeof(float)).CopyTo(result.AsSpan(position));
                position += sizeof(float);
            }
            return result;
        }
    }
}
