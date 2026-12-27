using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

internal static partial class DenoisingChecks
{
    // Change only the module names in a tiny synthetic file. The factors,
    // quantization and independent dense PyTorch reference stay identical.
    private static string FlatAdapter(string source, string file, DirectoryInfo destination)
    {
        string path = Path.Combine(source, file);
        if (new FileInfo(path).Length > (4 << 20)) throw new InvalidDataException("Expected a synthetic adapter.");
        var index = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ReadShard(index, path, 1 << 20);
        var target = index.Values.OrderBy(t => t.Offset).Select(t => t with { Name = Flatten(t.Name) }).ToArray();
        byte[] bytes = File.ReadAllBytes(path);
        using var output = File.Create(Path.Combine(destination.FullName, file));
        output.Write(HubClient.CompactHeader(target));
        foreach (var t in target)
            output.Write(bytes.AsSpan(checked((int)t.Offset), checked((int)t.Length)));
        return destination.FullName;

        static string Flatten(string key)
        {
            foreach (string prefix in new[] { "transformer.", "model.diffusion_model.", "diffusion_model." })
                if (key.StartsWith(prefix, StringComparison.Ordinal)) { key = key[prefix.Length..]; break; }
            int marker = key.IndexOf(".lora", StringComparison.Ordinal);
            if (marker < 0 && key.EndsWith(".alpha", StringComparison.Ordinal)) marker = key.Length - 6;
            if (marker <= 0) throw new InvalidDataException("Unexpected synthetic pair.");
            string group = key.StartsWith("token_refiner.", StringComparison.Ordinal) ? "lora_transformer_" : "lora_unet_";
            return group + key[..marker].Replace('.', '_') + key[marker..];
        }
    }
}
