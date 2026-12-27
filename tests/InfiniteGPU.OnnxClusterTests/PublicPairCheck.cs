using System.Buffers.Binary;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Compare two public artifacts from one commit against an independent
/// PyTorch computation. All reads are from a small verified offline fixture.</summary>
internal static class PublicPairCheck
{
    private const string Repository = "hf-internal-testing/tiny-random-bert";
    private const string Revision = "f171d7baecaf37b5da5a3616d8833b9969753535";

    internal static async Task<int> RunAsync(string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = limit.Token;
        var root = Path.GetFullPath(directory);
        var weights = OfflineCheckpoint.Read(Path.Combine(root, "model.safetensors"), 520212,
            "965f02b6a7e5520fc12f710e4e3b6132f697f1c8f648819553c5ade86752d2de");
        var config = OfflineCheckpoint.Read(Path.Combine(root, "config.json"), 548,
            "54f9f0001ec62b6a53072a7c9d1b630e346ae51fca14a5799e54f0d918281872");
        var onnx = OfflineCheckpoint.Read(Path.Combine(root, "onnx/model.onnx"), 449599,
            "083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93");
        long offset = 8 + BinaryPrimitives.ReadInt64LittleEndian(weights);
        using var transport = new OfflineCheckpoint(Repository, Revision, config, "model.safetensors", weights,
            [(offset, weights.LongLength - offset)], onnx.Length);
        using var hub = new HubClient(transport);
        var request = new GraphImport(Guid.NewGuid(), Repository, Revision, null, 16, true, 1, true,
            LibraryTask: "feature-extraction", ClassName: "BertModel");
        // The published ONNX artifact exposes hidden states. The encoder also returns its pooler.
        int comparisons = await ReferencePlans.CheckPlansAsync(root, onnx,
            ["input_ids", "attention_mask", "token_type_ids"], ["last_hidden_state"], hub, ct);
        comparisons += await ReferencePlans.CaptureAsync(root, transport, hub, request,
            ["last_hidden_state", "pooler_output"], ct);
        Console.WriteLine($"PASS public pair, comparisons={comparisons}, ranges={transport.Ranges}, payloadBytes={transport.PayloadBytes}.");
        return 0;
    }
}
