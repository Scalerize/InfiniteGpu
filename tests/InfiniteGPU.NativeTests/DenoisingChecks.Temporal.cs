using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static async Task TemporalAsync(string reference, CancellationToken ct)
    {
        set_num_threads(1);
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Temporal-");
        try
        {
            foreach (string variant in new[] { "temporal", "conditioned" })
            {
                string sample = Path.Combine(reference, variant);
                using var hub = new HubClient(new RepositoryFixture(Path.Combine(sample, "source")));
                var inspected = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
                var catalog = inspected.ForCatalog();
                if (catalog.RequiredRuntime != PipelineBundle.ComponentRuntime ||
                    catalog.Architecture != DiffusionArchitecture.TemporalUnet || catalog.Network?.Blocks != 3 ||
                    !catalog.Supports("text-to-video") || catalog.Supports("image-to-video") ||
                    catalog.Layout?.Diffusion is not { TemporalScale: 1, SpatialScale: 8, LatentChannels: 4, TemporalUnet: { } path } layout ||
                    (path.HistoryWidth > 0) != (variant == "conditioned"))
                    throw new InvalidDataException("Unexpected temporal U-Net configuration.");
                TemporalMetadata(sample, inspected, layout);
                var policy = new HubReadPolicy().ForWorker(catalog.CheckpointHeaders());
                var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
                await CheckNativeStagesAsync(hub, catalog, worker, policy, sample, root.CreateSubdirectory(variant), false, ct);
                if (Tensor.TotalCount != count) throw new InvalidDataException("A video layer retained a tensor.");
            }
        }
        finally { root.Delete(true); }
    }

    private static void TemporalMetadata(string sample, PipelineBundle bundle, DiffusionLayout layout)
    {
        var config = JsonSerializer.Deserialize<UnetConfig>(File.ReadAllBytes(Path.Combine(sample, "source", "unet",
            "config.json")), ComponentCheckpoint.Encoding)!;
        var entries = bundle.Index!;
        void Reject(UnetConfig shape, WeightSlice[] weights)
        {
            try { new UnetDirectory(shape, weights).Validate(layout.LatentChannels, layout.ContextWidth); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A malformed U-Net passed inspection.");
        }
        Reject(config with { ConditioningLayers = config.ConditioningLayers + 1 }, entries);
        Reject(config with { NormNumGroups = 3 }, entries);
        Reject(config with { InChannels = 5 }, entries);
        Reject(config with { UpBlockTypes = [] }, entries);
        Reject(config, entries.Where(t => t.Name != "unet.mid_block.resnets.0.conv1.bias").ToArray());
        Reject(config, entries.Select(t => t.Name == "unet.up_blocks.0.temp_convs.0.conv1.2.weight"
            ? t with { Dimensions = [64, 64, 1, 3, 1] } : t).ToArray());

        var replay = JsonSerializer.Deserialize<DiffusionLayout>(JsonSerializer.SerializeToUtf8Bytes(layout))!;
        var size = new RenderExtent(320, 192, 12, 12, false);
        var peak = layout.Estimate(size, 0, 64);
        var again = replay.Estimate(size, 0, 64);
        var longer = layout.Estimate(size with { Frames = 24 }, 0, 64);
        long frames = 12L * 320 * 192;
        if (peak.PeakBytes.Length != 3 || !peak.PeakBytes.SequenceEqual(again.PeakBytes) ||
            longer.LatentBytes != 2 * peak.LatentBytes ||
            longer.PeakBytes[2] - peak.PeakBytes[2] != 6 * frames * sizeof(float) + peak.LatentBytes ||
            config.ConditioningLayers > 0 && longer.PeakBytes[1] - peak.PeakBytes[1] != 16 * peak.LatentBytes ||
            config.ConditioningLayers == 0 && longer.PeakBytes[1] - peak.PeakBytes[1] <= 16 * peak.LatentBytes)
            throw new InvalidDataException("A serialized video workspace changed shape or retained frame activations.");
        Console.WriteLine($"PASS temporal U-Net metadata, 6 invalid profiles, 12-frame and 24-frame decoder estimates {peak.PeakBytes[2]} and {longer.PeakBytes[2]} B.");
    }
}
