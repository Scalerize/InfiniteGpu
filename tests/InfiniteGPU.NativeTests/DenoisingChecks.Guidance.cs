using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class DenoisingChecks
{
    // Each prediction role loads its own compact archive. The only inter-role
    // dependency is the two isolated pipes and their bounded direct-link proxy.
    private static async Task GuidanceAsync(string videos, string cog, string experts, CancellationToken ct)
    {
        await CheckGuidanceProtocolAsync(ct);
        await NativeAsync(videos, ct, project: true, guided: true);
        await JointAsync(cog, ct, project: true, guided: true);
        await ExpertPhasesAsync(experts, ct, guided: true);
        Console.WriteLine("PASS simultaneous guidance, T5 intervals, image and text, mixed experts, branch isolation.");
    }

    private static void PairGuidanceStages(PipelineBundle bundle, PipelineStage[] stages,
        PipelineRuntimeLimits limits, bool image)
    {
        var geometry = bundle.Layout!.Diffusion!;
        var path = geometry.Denoising!;
        var size = new RenderExtent(limits.DiffusionVideoWidth, limits.DiffusionVideoHeight,
            limits.DiffusionVideoFrames, limits.DiffusionTextLength, image);
        var budget = geometry.Estimate(size, 0, limits.PrefillChunkTokens);
        int next = 0;
        for (int i = 0; i < stages.Length; i++)
        {
            var stage = stages[i];
            var profile = Pair(stage.First, limits.DiffusionGuidance);
            bool target = stage.First >= path.Denoise && stage.First <= path.LastDenoise;
            if ((profile != null) != target || Pair(stage.First, 1) != null)
                throw new InvalidDataException("A serial operation requested a second worker or lost a guided step.");
            if (profile == null) continue;
            if (profile.First != next || profile.End <= next || profile.LatentBytes != budget.LatentBytes ||
                profile.PromptBytes != (long)limits.DiffusionTextLength * path.TextWidth * sizeof(float))
                throw new InvalidDataException("Incompatible guidance communication or step budget.");
            next = profile.End;
            stages[i] = stage with { Guidance = profile };
        }
        if (next != limits.DiffusionSteps || new PipelinePartition(stages).ValidateStages() != path.Blocks)
            throw new InvalidDataException("Parallel guidance changed the schedule.");

        PipelineGuidance? Pair(int block, double scale) => geometry.PairedGuidance(size, block,
            limits.DiffusionSteps, scale, new PipelineRuntimeLimits().DiffusionGuidance);
    }

    private static async Task<PipelineReply> PairedRunAsync(string work, string model,
        PipelineParameters parameters, CancellationToken ct)
    {
        var limits = parameters.Pipeline.Limits!;
        var partition = parameters.Partition!;
        var p = partition.Stages[partition.Index].Guidance!;
        long maximum = (long)limits.MaxActivationMiB << 20;
        var receipt = Guid.NewGuid();
        var scope = GuidanceSeat.Session(receipt);
        var wire = new GuidanceWire(p, scope, maximum);
        var fallback = parameters.SerialGuidance();
        if (fallback.Partition?.Stages[partition.Index].Guidance != null ||
            !ReferenceEquals(parameters.Pipeline, fallback.Pipeline) ||
            !partition.Stages.Skip(partition.Index + 1).SequenceEqual(fallback.Partition!.Stages.Skip(partition.Index + 1)) ||
            partition.Stages[partition.Index].Guidance != p)
            throw new InvalidDataException("A serial fallback changed the pinned job or a later phase.");
        var leader = parameters with { GuidanceSeat = new(scope, false) };
        string work2 = Directory.CreateDirectory(Path.Combine(work, "negative")).FullName;
        var partner = parameters with
        {
            Inputs = [], GuidanceSeat = new(scope, true), Partition = partition with { Input = null },
            Pipeline = parameters.Pipeline with { Inputs = [], Limits = limits with { DiffusionSeed = null } }
        };
        try
        {
            PipelineRunner.RunModel(work, model, leader, limits, 1, ct);
            throw new InvalidDataException("A signed pair ran without a direct channel.");
        }
        catch (GuidanceTransportException) { }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(60));
        using var positive = new GuidanceLoop();
        using var negative = new GuidanceLoop();
        using var network = new GuidanceNetwork();
        var token = lifetime.Token;
        var A = Run(leader, work, positive.Worker);
        var B = Run(partner, work2, negative.Worker);
        var up = wire.BridgeAsync(false, positive.Host, network.Worker, token);
        var down = wire.BridgeAsync(true, negative.Host, network.Host, token);
        Task[] operations = [A, B, up, down];
        try
        {
            await Task.WhenAll(operations.Select(Guard));
        }
        catch
        {
            foreach (var task in operations)
                if (task.IsFaulted) await task;
            throw;
        }

        await Task.WhenAll(wire.ConfirmAsync(network.Host, (value, _) => Task.FromResult(value == receipt), token),
            wire.SealAsync(network.Worker, receipt, token));
        long body = GuidanceWire.Validate(p, maximum);
        long frames = 8 + 2 * (p.End - p.First) + GuidanceWire.Fragments(p) + GuidanceWire.Acknowledgements(p);
        if ((await B).Format != "guidance" || (await A).Format != "igpa" ||
            network.Worker.SentBytes + network.Worker.ReceivedBytes != body + frames ||
            network.Worker.SentBytes != network.Host.ReceivedBytes || network.Worker.ReceivedBytes != network.Host.SentBytes ||
            positive.Worker.SentBytes != negative.Worker.ReceivedBytes ||
            negative.Worker.SentBytes != positive.Worker.ReceivedBytes || Directory.EnumerateFiles(work2).Any())
            throw new InvalidDataException("An unexpected payload or worker-owned output crossed the guidance link.");
        Console.WriteLine($"PASS guidance block {p.Block} steps [{p.First},{p.End}), payload={p.PayloadBytes}, framed={body}.");
        return await A;

        Task<PipelineReply> Run(PipelineParameters request, string directory, IMessageChannel link) =>
            Task.Factory.StartNew(() => PipelineRunner.RunModel(directory, model, request, request.Pipeline.Limits!, 1, token, guidance: link),
                token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        async Task Guard(Task operation)
        {
            try { await operation; }
            catch { await lifetime.CancelAsync(); throw; }
        }
    }
}
