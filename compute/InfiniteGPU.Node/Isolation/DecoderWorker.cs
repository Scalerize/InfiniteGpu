using System.Diagnostics;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using TorchSharp;

namespace InfiniteGPU.Node;

internal sealed record IsolatedAssignment(StageDefinition Definition, bool Tokenizer, int FrameLimit, int Threads,
    string ProjectionDevice, int DirectXMiB, long? DirectXLuid, MediaInput[]? Media = null, long PhaseBytes = 0);
internal sealed record IsolatedStatistics(ProjectionUsage? Accelerator, long ActiveTicks, long WorkingSet,
    ProjectionTimingsDto? Projections = null);

internal static class DecoderWorker
{
    internal static async Task<int> RunAsync(long memory, CancellationToken ct)
    {
        await using var pipe = new DecoderChannel(Console.OpenStandardInput(), Console.OpenStandardOutput());
        var setup = (await pipe.ReceiveAsync(ClusterProtocol.ControlBytes, ct)).Read<IsolatedAssignment>(MessageKind.Assignment);
        var definition = setup.Definition ?? throw new InvalidDataException("A decoder stage is required.");
        definition.Validate(memory);
        if (setup.FrameLimit < 1024 || setup.FrameLimit > memory || setup.Threads < 1 ||
            setup.ProjectionDevice is not ("cpu" or "auto" or "directx" or "cuda") || setup.DirectXMiB < 1)
            throw new InvalidDataException("Invalid local decoder resources.");
        bool codes = definition.First && definition.Config.Hybrid?.Feedback != null;
        if ((setup.Media != null || codes) && !setup.Tokenizer)
            throw new InvalidDataException("A media decoder requires a tokenizer.");
        MediaInput.Validate(definition, setup.Media);
        using var source = setup.Media != null && definition.Config.CrossAttention != null
            ? new EncoderPromptTokenizer(Environment.CurrentDirectory, definition, setup.Media) : null;
        using var media = setup.Media != null && source == null
            ? new ProjectedPromptTokenizer(Environment.CurrentDirectory, definition, setup.Media, ct) : null;
        using var plain = setup.Tokenizer && setup.Media == null && !codes
            ? new DecoderTokenizer(Environment.CurrentDirectory, Environment.CurrentDirectory,
                definition.Workload.Training ? null : definition.Config.Gated?.BosTokenId) : null;
        var options = new ComputeOptions
        {
            Threads = Math.Min(setup.Threads, Environment.ProcessorCount),
            MemoryCeilingMiB = checked((int)(memory >> 20)), ProjectionDevice = setup.ProjectionDevice,
            DirectXMiB = setup.DirectXMiB, DirectXLuid = setup.DirectXLuid
        };
        if (definition.Workload.PhaseWeights ? setup.PhaseBytes <= 0 : setup.PhaseBytes != 0)
            throw new InvalidDataException("Mismatched weight storage allowance.");
        long waitingForWeights = 0;
        void Replace(int phase, CancellationToken token)
        {
            long since = Stopwatch.GetTimestamp();
            pipe.RequestPhase(phase, token);
            Interlocked.Add(ref waitingForWeights, Stopwatch.GetTimestamp() - since);
        }

        using var phases = definition.Workload.PhaseWeights
            ? new PhasedWeights(Environment.CurrentDirectory, definition, setup.PhaseBytes, Replace) : null;
        IWeights weights = phases ?? (IWeights)new SafeTensorArchive(Environment.CurrentDirectory,
            checked((int)Math.Min(int.MaxValue, memory)));
        torch.set_num_threads(options.Threads);
        ProjectionTimingsDto? timings = null;
        using var accelerator = ProjectionRuntime.Open(options, definition.Config, definition.Workload, definition.PeakBytes,
            ct, result => timings = result);
        var device = options.ProjectionDevice == "cuda" ? torch.CUDA : torch.CPU;
        await using var stage = new DecoderStage(definition, weights, memory, device, ct, accelerator?.Device,
            Environment.CurrentDirectory);
        media?.Attach(stage);
        source?.Attach(stage);
        using var feedback = codes ? new CodebookFeedback(stage, Environment.CurrentDirectory) : null;
        IDecoderTokenizer? tokenizer = (IDecoderTokenizer?)feedback ?? (IDecoderTokenizer?)source ?? (IDecoderTokenizer?)media ?? plain;
        await ServeAsync();
        return 0;

        async Task ServeAsync()
        {
            long ticks = 0;
            IsolatedStatistics Statistics()
            {
                var usage = accelerator?.Usage;
                return new(usage, Stopwatch.GetElapsedTime(0, ticks).Ticks,
                    Environment.WorkingSet, usage?.Recovered == true ? null : timings);
            }
            await pipe.SendJsonAsync(MessageKind.Ready, Statistics(), ct);
            while (true)
            {
                var packet = await pipe.ReceiveAsync(setup.FrameLimit, ct);
                if (packet.Kind == MessageKind.Finish) return;
                if (tokenizer != null && packet.Kind is MessageKind.EncodeText or MessageKind.DecodeTokens)
                {
                    await IsolatedTokenizer.RespondAsync(pipe, packet, tokenizer, setup.FrameLimit, ct);
                    continue;
                }
                if (packet.Kind is MessageKind.GetCheckpoint or MessageKind.SaveAdapter)
                {
                    bool restore = packet.Kind == MessageKind.GetCheckpoint;
                    int version = packet.Read<int>(packet.Kind);
                    stage.TransferCheckpoint(restore ? pipe.Input : pipe.Output, version, restore, ct);
                    await pipe.SendJsonAsync(MessageKind.Checkpoint, version, ct);
                    continue;
                }
                if (packet.Kind == MessageKind.Inventory)
                {
                    await pipe.SendJsonAsync(MessageKind.Inventory, Statistics(), ct);
                    continue;
                }
                packet.Ensure(MessageKind.Execute);
                var request = DecoderCodec.ReadRequest(packet.Body, setup.FrameLimit);
                long paused = Interlocked.Read(ref waitingForWeights);
                long start = Stopwatch.GetTimestamp();
                var reply = await stage.RunAsync(request, ct);
                long elapsed = Stopwatch.GetTimestamp() - start;
                // Keep end-to-end link timings, but never include a weight transfer in billable CPU time.
                if (request.Op is not (DecoderOp.Snapshot or DecoderOp.Restore))
                    ticks += Math.Max(0, elapsed - (Interlocked.Read(ref waitingForWeights) - paused));
                // Keep the process boundary lossless, including BF16 stages. Only network links compact activations.
                await DecoderCodec.SendReplyAsync(pipe, reply, (float)Stopwatch.GetElapsedTime(0, elapsed).TotalMilliseconds, false, ct);
            }
        }
    }
}
