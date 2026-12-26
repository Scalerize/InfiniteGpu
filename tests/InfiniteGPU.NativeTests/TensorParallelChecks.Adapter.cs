using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

internal static partial class TensorParallelChecks
{
    private static byte[] GenerateAdapter(StageDefinition stage)
    {
        var result = new AdapterCheckpoint(stage).Allocate(out int offset);
        var random = new Random(782);
        // Both factors need distinct nonzero rows to detect incorrect channel permutations.
        foreach (ref var value in MemoryMarshal.Cast<byte, float>(result.AsSpan(offset)))
            value = (random.NextSingle() - .5f) * .1f;
        return result;
    }

    private static async Task RestoreRankAsync(DecoderStage stage, byte[] checkpoint, int version)
    {
        var definition = stage.Definition;
        var layout = new AdapterCheckpoint(definition);
        var shape = definition.Layers.Slice!.Local(definition.Config.Shape);
        long elements = AdapterLayout.Elements(shape, definition.Layers, definition.Workload.AdapterRank);
        var data = AdapterArchive.Select(definition, [checkpoint]);
        if (layout.Length != data.Length || data.Length - layout.HeaderLength != elements * sizeof(float) ||
            (elements == 0) != AdapterLayout.Empty(shape, definition.Layers))
            throw new InvalidDataException("Mismatched local adapter budget.");
        var release = new DecoderRequest(DecoderOp.Release, Guid.NewGuid());
        if (!definition.First)
        {
            try
            {
                DecoderPayload.ValidateFollower(definition, release);
                throw new Exception("Follower accepted the base version on an adapted model.");
            }
            catch (InvalidDataException) { }
        }
        await RejectVersionAsync(release);
        if (elements != 0)
        {
            var invalid = (byte[])data.Clone();
            BitConverter.TryWriteBytes(invalid.AsSpan(^sizeof(float)), float.NaN);
            try
            {
                stage.TransferCheckpoint(new MemoryStream(invalid), version, true, default);
                throw new Exception("A non-finite adapter was accepted.");
            }
            catch (InvalidDataException) { }
            await RejectVersionAsync(release with { Version = version });
        }
        stage.TransferCheckpoint(new MemoryStream(data), version, true, default);
        await RejectVersionAsync(release with { Version = version - 1 });
        foreach (bool restore in new[] { true, false })
        {
            try
            {
                stage.TransferCheckpoint(new MemoryStream(data), version, restore, default);
                throw new Exception("Tensor inference accepted an adapter replacement or export.");
            }
            catch (InvalidOperationException) { }
        }

        async Task RejectVersionAsync(DecoderRequest request)
        {
            try
            {
                await stage.RunAsync(request, default);
                throw new Exception("An inactive adapter version was accepted.");
            }
            catch (InvalidOperationException) { }
        }
    }

    private static void ValidateResume(ClusterJob job)
    {
        job.ValidatePurpose();
        foreach (var invalid in new[]
        {
            job with { Resume = false },
            job with { Epochs = 1 },
            job with { Workload = job.Workload with { InferenceOnly = false } },
            job with { Workload = job.Workload with { AdapterRank = 0 } }
        })
        {
            try { invalid.ValidatePurpose(); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("An incompatible tensor adapter assignment passed validation.");
        }
    }
}
