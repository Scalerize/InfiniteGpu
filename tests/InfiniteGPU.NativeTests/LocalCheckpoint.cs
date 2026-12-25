using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static class LocalCheckpoint
{
    internal static void Materialize(SafeTensorArchive archive, PipelineNetwork network, LayerRange layers,
        string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".safetensors", StringComparison.Ordinal) || name == "model.safetensors.index.json") continue;
            if (HubClient.StageMetadata(name, network, layers)) File.Copy(file, Path.Combine(destination, name));
        }
        var sourceWeights = network.PatchDetection?.Positions == null ? archive.Tensors :
            network.StageIndex(archive.Tensors.ToArray());
        var weights = sourceWeights.Where(w => network.Includes(w.Name, layers)).ToArray();
        Write(destination, weights);
    }

    internal static void Write(string destination, WeightSlice[] weights)
    {
        using var output = File.Create(Path.Combine(destination, "model.safetensors"));
        output.Write(HubClient.CompactHeader(weights));
        byte[] buffer = new byte[131072];
        foreach (var group in weights.GroupBy(t => t.File))
        {
            using var input = File.OpenRead(group.Key);
            foreach (var tensor in group)
            {
                input.Position = tensor.Offset;
                long left = tensor.Length;
                while (left > 0)
                {
                    int n = (int)Math.Min(buffer.Length, left);
                    input.ReadExactly(buffer.AsSpan(0, n));
                    output.Write(buffer, 0, n);
                    left -= n;
                }
            }
        }
    }
}
