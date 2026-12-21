using System.Diagnostics;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;
using TorchSharp;

namespace InfiniteGPU.Node;

internal static class ClusterParticipant
{
    private sealed record Summary(string? Text, double? InitialLoss, double? Loss, long Sent, long Received, int DirectLinks,
        LinkSample[]? Paths = null, GenerationUsage? Usage = null);
    internal static async Task<int> RunAsync(IConfiguration config, ComputeOptions options, CancellationToken ct)
    {
        using var broker = await ProviderConnection.OpenAsync(options, ct);
        await using var control = await broker.ControlAsync(ct);
        var self = (await control.ReceiveAsync(ClusterProtocol.ControlBytes, ct)).Read<WorkerAssignment>(MessageKind.Assignment);
        var job = self.Job;
        job.Model.Validate();
        if (self.Stop is { } stop && (self.Index != 0 || job.Epochs != 0 || stop.Count is < 1 or > 4 ||
            stop.Any(x => x is not { Length: > 0 and <= 128 })))
            throw new InvalidDataException("Invalid stop strings.");
        if (job.Layers.Length is < 1 or > 256 || (uint)self.Index >= job.Layers.Length ||
            job.FrameLimit > options.FrameLimit || job.FrameLimit < 1024 ||
            job.Workload.ContextTokens > options.ContextTokens || job.Workload.ChunkTokens > options.PrefillChunkTokens ||
            job.Workload.ConcurrentSequences > options.MaxInflight || job.Workload.WeightBytes is not (2 or 4) ||
            job.Workload.WeightBytes == 2 && (job.Model.Config.Dtype ?? job.Model.Config.TorchDtype) != "bfloat16" ||
            job.MaxTrainingSteps is < 1 or > 1000000 || job.Epochs < 0 || job.Epochs > job.MaxTrainingSteps ||
            job.SequencesPerStep is < 1 or > 32 || job.DatasetBytes is < 0 or > TrainingText.MaxFileBytes ||
            job.Workload.LeaderScratchBytes != TrainingText.ScratchBytes(job.DatasetBytes) ||
            job.SequenceCount is < 1 or > 128 ||
            (job.Epochs > 0 || !job.JsonLines) && job.SequenceCount != 1 ||
            job.Epochs == 0 && (job.SequencesPerStep != 1 || job.DatasetBytes > 0 ||
                (long)job.SequenceCount * job.MaxNewTokens > 8192) ||
            job.Epochs > 0 && !job.Workload.Training || job.Epochs == 0 && job.MaxNewTokens is < 1 or > 8192 ||
            self.Index != 0 && self.Prompt != null || self.StartupSeconds is < 1 or > 86400 ||
            self.WorkSeconds is < 1 or > 604800 || self.IdleSeconds is < 1 or > 3600)
            throw new InvalidDataException("This assignment exceeds provider limits.");
        long memory = options.MemoryCeilingMiB * 1048576L;
        var definition = self.Definition;
        definition.Validate(memory);
        var root = config["cache"] ?? TensorCache.ProviderRoot;
        var capacity = options.WeightCacheMiB * 1048576L - (self.Index == 0 ? job.Workload.LeaderScratchBytes : 0);
        if (capacity <= 0) throw new InvalidDataException("Dataset exceeds the provider storage limit.");
        using var cache = new TensorCache(root, capacity);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(self.StartupSeconds));
        var token = lifetime.Token;
        using var hub = new HubClient();
        var manifest = await cache.ManifestAsync(hub, job.Model, definition, token);
        var fetchStart = Stopwatch.GetTimestamp();
        var transfer = await cache.FetchAsync(hub, manifest, memory, token, recordProvider: true);
        double fetchMs = Stopwatch.GetElapsedTime(fetchStart).TotalMilliseconds;
        NodeApplication.Write(new { phase = "weights", percent = 9, self.Index, first = definition.Layers.Start,
            count = definition.Layers.Count, transfer, fetchMs });
        using var tokenizer = self.Index == 0 ? new DecoderTokenizer(await cache.FetchTokenizerAsync(hub, job.Model, token)) : null;
        int[][] tokens = [];
        using var training = self.Index == 0 && job.Epochs > 0 ? new TrainingCorpus(job, root) : null;
        int total = 0;
        if (tokenizer != null)
        {
            if (training == null)
            {
                var input = self.Prompt ?? throw new InvalidDataException("A prompt is required.");
                tokens = TrainingText.Inline(input, job.JsonLines).Take(job.SequenceCount + 1)
                    .Select(x => tokenizer.Encode(x)).ToArray();
                if (tokens.Length != job.SequenceCount ||
                    tokens.Any(t => t.Length < 1 || t.Length > job.Workload.ContextTokens))
                    throw new InvalidDataException("The prompts exceed the model context or differ from the batch.");
                total = checked(job.SequenceCount * job.MaxNewTokens);
            }
            else
            {
                if (job.DatasetBytes > 0) await broker.LoadDatasetAsync(control, self, tokenizer, training, token);
                else training.Inline(self.Prompt ?? throw new InvalidDataException("A dataset is required."), tokenizer, token);
                total = training.Steps;
            }
        }
        torch.set_num_threads(options.Threads);
        using var accelerator = ProjectionRuntime.Open(options, definition.Config, definition.Workload,
            definition.PeakBytes);
        await using var local = new DecoderStage(definition, cache, memory, torch.CPU, token, accelerator?.Device);
        var stage = new MeasuredStage(local);
        int startVersion = job.Resume ? await broker.RestoreAsync(control, self, stage, token) : 0;
        var ready = new WorkerReady(transfer.AssignedBytes, transfer.DownloadedBytes, transfer.Tensors,
            Environment.WorkingSet, Environment.ProcessId, startVersion, total);
        await control.SendJsonAsync(MessageKind.Ready, ready, token);
        (await control.ReceiveAsync(256, token)).Ensure(MessageKind.Begin);
        lifetime.CancelAfter(TimeSpan.FromSeconds(self.WorkSeconds));
        var result = self.Index == 0
            ? await LeadAsync(broker, control, self, stage, tokenizer!, tokens, training, total, token)
            : await FollowAsync(broker, self, stage, token);
        string? sha = null;
        long bytes = 0;
        if (job.Epochs > 0)
        {
            if (stage.Version <= startVersion) throw new InvalidOperationException("No adapter update.");
            var snapshot = await stage.SaveAsync(token);
            bytes = snapshot.Length;
            sha = await broker.UploadAsync(control, snapshot, token);
        }

        var report = new WorkerResult(self.Index, stage.Version, stage.DurationTicks, stage.Calls, result.Sent,
            result.Received, stage.Positions, result.Text, result.InitialLoss, result.Loss, sha, bytes, result.DirectLinks,
            result.Paths, result.Usage, accelerator?.Usage);
        await control.SendJsonAsync(MessageKind.Completed, report, token);
        (await control.ReceiveAsync(64, token)).Ensure(MessageKind.Accepted);
        NodeApplication.Write(new { phase = "committed", percent = 100, self.Index, stage.Version, stage.Positions,
            stage.Calls, stage.DurationTicks, result.Sent, result.Received, result.DirectLinks, report.DirectX });
        return 0;
    }

    private static async Task<Summary> FollowAsync(ProviderConnection broker, WorkerAssignment self,
        MeasuredStage stage, CancellationToken ct)
    {
        await using var channel = await broker.LinkAsync(self, self.Index, ct);
        var job = self.Job;
        // A leader is another provider, not an administrator. Bound its work with the assigned job.
        long maxPositions = job.Epochs > 0 ? (long)job.MaxTrainingSteps * job.SequencesPerStep * job.Workload.ChunkTokens
            : (long)job.Workload.ContextTokens * job.SequenceCount;
        long maxCalls = job.Epochs > 0 ? (long)job.MaxTrainingSteps * (3 * job.SequencesPerStep + 4) + 4 :
            (job.Workload.ContextTokens + (long)job.MaxNewTokens + 4) * job.SequenceCount;
        while (true)
        {
            var frame = await channel.ReceiveAsync(job.FrameLimit, ct);
            if (frame.Kind == MessageKind.Finish) break;
            frame.Ensure(MessageKind.Execute);
            var request = DecoderCodec.ReadRequest(frame.Body, job.FrameLimit);
            if (stage.Calls >= maxCalls || request.Op is DecoderOp.Snapshot or DecoderOp.Restore ||
                request.Op is DecoderOp.Forward or DecoderOp.Decode && (request.Tokens != null ||
                    request.Activations == null || request.Activations.Length > (long)job.Workload.ChunkTokens * job.Model.Config.HiddenSize ||
                    stage.Positions + (long)request.Activations.Length / job.Model.Config.HiddenSize > maxPositions) ||
                job.Epochs == 0 && request.Op is not (DecoderOp.Decode or DecoderOp.Release) ||
                job.Epochs > 0 && request.Op is DecoderOp.Decode or DecoderOp.Project ||
                request.Op == DecoderOp.Commit && (request.StepSize <= 0 || request.StepSize > job.LearningRate))
                throw new InvalidDataException("Operation outside the assignment.");
            var start = Stopwatch.GetTimestamp();
            var reply = await stage.RunAsync(request, ct);
            float workMs = (float)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await DecoderCodec.SendReplyAsync(channel, reply, workMs, job.Workload.WeightBytes == 2, ct);
        }
        return new(null, null, null, channel.SentBytes, channel.ReceivedBytes, channel is SocketChannel ? 0 : 1);
    }

    private static async Task<Summary> LeadAsync(ProviderConnection broker, IMessageChannel control, WorkerAssignment self,
        MeasuredStage stage, DecoderTokenizer tokenizer, int[][] ids, TrainingCorpus? training, int total, CancellationToken ct)
    {
        var job = self.Job;
        var callbacks = Enumerable.Range(1, job.Layers.Length - 1)
            .Select(i => broker.LinkAsync(self, i, ct)).ToArray();
        IMessageChannel[] channels;
        try { channels = await Task.WhenAll(callbacks); }
        catch
        {
            foreach (var task in callbacks.Where(t => t.IsCompletedSuccessfully)) await task.Result.DisposeAsync();
            throw;
        }

        var parts = channels.Select((c, i) => new RemoteStage(new StageDefinition(job.Model.Config,
            job.Workload, job.Layers[i + 1]), c, job.FrameLimit)).ToArray();
        await using var pipeline = new DecoderPipeline(new IDecoderStage[] { stage }.Concat(parts), stage.Version);
        string? text = null;
        double? first = null;
        double? last = null;
        GenerationUsage? usage = null;
        long previous = 0;
        async Task ProgressAsync(ClusterProgress report, bool final = false)
        {
            if (!final && report.Completed != total && previous != 0 && Stopwatch.GetElapsedTime(previous).TotalMilliseconds < 250) return;
            previous = Stopwatch.GetTimestamp();
            await control.SendJsonAsync(MessageKind.Progress, report, ct);
            NodeApplication.Write(new { phase = report.Phase, percent = Math.Clamp(10 + 85 * report.Completed / total, 10, 95),
                report.Completed, report.Total, report.Loss, report.Version });
        }
        if (job.Epochs > 0)
        {
            int completed = 0;
            int stepsPerEpoch = total / job.Epochs;
            double accumulatedLoss = 0;
            long targets = 0;
            foreach (var batch in training!.Batches(ct))
            {
                var update = await pipeline.TrainBatchAsync(batch, job.LearningRate, 1, ct);
                accumulatedLoss += update.Loss * update.Examples;
                targets += update.Examples;
                double mean = accumulatedLoss / targets;
                await ProgressAsync(new("training", ++completed, total, update.Version, mean, update.GradientNorm));
                if (completed % stepsPerEpoch != 0) continue;
                // First and last must cover the same corpus. Individual batches need not have the same difficulty.
                first ??= mean;
                last = mean;
                accumulatedLoss = 0;
                targets = 0;
            }
        }
        else
        {
            var outputs = Array.ConvertAll(ids, _ => new CompletionText(job.MaxNewTokens, self.Stop, tokenizer.Decode));
            var finish = new string[outputs.Length];
            int completed = 0;
            bool Stop(int row, int id) => outputs[row].Append(id, job.Model.Config.IsEnd(id));
            await foreach (var item in pipeline.GenerateBatchAsync(ids, job.MaxNewTokens, ct, Stop, stopAtContext: true))
            {
                var output = outputs[item.Sequence];
                if (item.Position != output.Count - 1) throw new InvalidDataException("Unordered batch output.");
                if (item.Final) finish[item.Sequence] = output.FinishReason;
                completed += item.Final && job.JsonLines ? job.MaxNewTokens - item.Position : 1;
                if (job.JsonLines)
                    await ProgressAsync(new("inference", completed, total, stage.Version));
                else if (item.Final || previous == 0 || Stopwatch.GetElapsedTime(previous).TotalMilliseconds >= 250)
                {
                    var partial = output.StreamingPrefix(item.Final);
                    await ProgressAsync(new("inference", completed, total, stage.Version,
                        Text: partial.Length <= 16384 ? partial : null), item.Final);
                }
            }
            if (job.JsonLines && completed != total || finish.Any(reason => reason == null))
                throw new InvalidDataException("Incomplete prompt batch.");
            usage = new(ids.Sum(input => input.Length), Array.ConvertAll(outputs, x => x.Count), finish,
                Array.ConvertAll(ids, x => x.Length), Array.ConvertAll(outputs, x => x.EndTokenId));
            text = job.JsonLines ? System.Text.Json.JsonSerializer.Serialize(outputs.Select(s => s.Text)) : outputs[0].Text;
        }
        return new(text, first, last, channels.Sum(c => c.SentBytes), channels.Sum(c => c.ReceivedBytes),
            channels.Count(c => c is not SocketChannel), parts.Select(p => p.Statistics).ToArray(), usage);
    }
}
