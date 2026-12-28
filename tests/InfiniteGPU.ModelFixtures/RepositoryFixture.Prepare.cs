using System.Security.Cryptography;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal sealed partial class RepositoryFixture
{
    internal static async Task PrepareAsync(string root, string destination, CancellationToken ct)
    {
        var handler = new RepositoryFixture(root);
        using var hub = new HubClient(handler);
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(Repository, Revision, ct), policy, ct);
        var network = bundle.Network!;
        var target = Directory.CreateDirectory(destination);
        long total = await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, target.FullName, ct);
        var full = new SafeTensorArchive(target.FullName);
        if (File.Exists(Path.Combine(target.FullName, "data.pkl")) || target.EnumerateFiles("*.bin").Any())
            throw new InvalidDataException("A torch.save container was staged into the sandbox.");
        if (network.Family == PipelineFamily.Diffusion)
        {
            var visited = new HashSet<string>();
            for (int i = 0; i < network.Blocks; i++)
            {
                var stage = Directory.CreateTempSubdirectory("InfiniteGPU-Fixture-");
                try
                {
                    var assigned = new LayerRange(i, 1);
                    await hub.MaterializeAsync(bundle, assigned, policy, stage.FullName, ct);
                    var part = new SafeTensorArchive(stage.FullName);
                    foreach (var tensor in part.Tensors)
                    {
                        if (!network.Includes(tensor.Name, assigned) ||
                            !ReadDigest(full.Resolve(tensor.Name)).SequenceEqual(ReadDigest(tensor)))
                            throw new InvalidDataException("Foreign or changed partial tensor.");
                        if (!visited.Add(tensor.Name) && network.BlockFor(tensor.Name) != PipelineNetwork.Shared)
                            throw new InvalidDataException("A video layer unexpectedly repeated a tensor.");
                    }
                }
                finally { stage.Delete(true); }
            }
            if (visited.Count != full.Tensors.Count) throw new InvalidDataException("Missing partial tensors.");
        }
        foreach (var item in bundle.Files.Where(f => f.Remote.EndsWith(".bin", StringComparison.Ordinal)))
        {
            int slash = item.Remote.IndexOf('/');
            string prefix = slash > 0 ? item.Remote[..slash] + "." : "";
            var raw = TorchCheckpoint.Read(handler._files[item.Remote].FullName, policy.MaxHeaderBytes);
            foreach (var slice in network.ImageLayout == null ? raw : network.StageIndex(raw))
                if (network.Includes(prefix + slice.Name, new(0, network.Blocks)) &&
                    !ReadDigest(full.Resolve(prefix + slice.Name)).SequenceEqual(ReadDigest(slice)))
                    throw new InvalidDataException("Partial conversion changed a tensor.");
        }
        Console.WriteLine($"PASS {bundle.Architecture} {full.Tensors.Count} tensors, {total} bytes, {handler._requests} requests (inspect + whole + partial).");
    }

    internal static byte[] ReadDigest(WeightSlice tensor)
    {
        if (tensor.SourceLayout?.Kernel == true) return KernelDigest(tensor.File, tensor);
        using var stream = File.OpenRead(tensor.File);
        stream.Position = tensor.Offset;
        byte[] data = new byte[checked((int)tensor.Length)];
        stream.ReadExactly(data);
        return SHA256.HashData(data);
    }
}
