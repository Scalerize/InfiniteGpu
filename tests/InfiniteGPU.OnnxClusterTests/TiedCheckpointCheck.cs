using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>torch.save can store the input embedding and prediction head at the exact same offset.</summary>
internal static class TiedCheckpointCheck
{
    internal static async Task<int> RunAsync(string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        await CheckAsync(Path.Combine(directory, "shared"), true, limit.Token);
        await CheckAsync(Path.Combine(directory, "clone"), false, limit.Token);
        return 0;
    }

    private static async Task CheckAsync(string root, bool shared, CancellationToken ct)
    {
        const string repository = "local/generated-decoder";
        var config = OfflineCheckpoint.Read(Path.Combine(root, "config.json"), 256 << 10);
        var weights = OfflineCheckpoint.Read(Path.Combine(root, "pytorch_model.bin"), 2 << 20);
        var revision = Convert.ToHexStringLower(SHA256.HashData(weights))[..40];
        var entries = JsonSerializer.Deserialize<long[][]>(OfflineCheckpoint.Read(Path.Combine(root, "regions.json"), 32 << 10));
        if (entries is not { Length: > 0 and <= 256 }) throw new InvalidDataException("Missing PyTorch storage ranges.");
        long end = 0;
        var regions = entries.Select(pair =>
        {
            if (pair is not [>= 0 and var offset, > 0 and var size] || offset < end || offset > weights.Length - size)
                throw new InvalidDataException("Invalid PyTorch storage range.");
            end = offset + size;
            return (offset, size);
        }).ToArray();
        using var transport = new OfflineCheckpoint(repository, revision, config, "pytorch_model.bin", weights, regions);
        using var hub = new HubClient(transport);
        var request = new GraphImport(Guid.NewGuid(), repository, revision, null, 16, true, 1, true,
            LibraryTask: "text-generation", ClassName: "GPT2LMHeadModel");
        try
        {
            int comparisons = await ReferencePlans.CaptureAsync(root, transport, hub, request, ["logits"], ct);
            if (!shared || comparisons != 8) throw new InvalidDataException("Unexpected torch.save capture result.");
            Console.WriteLine($"PASS tied checkpoint, comparisons={comparisons}, ranges={transport.Ranges}, payloadBytes={transport.PayloadBytes}.");
        }
        catch (CaptureIssue issue) when (!shared && issue.ForParameterCount(0).Stage == "binding")
        {
            if (transport.Ranges == 0 || transport.PayloadBytes != 0)
                throw new InvalidDataException("Independent regions must be detected from metadata alone.");
            Console.WriteLine("PASS distinct input and output storage rejected before any parameter fetch.");
        }
    }
}
