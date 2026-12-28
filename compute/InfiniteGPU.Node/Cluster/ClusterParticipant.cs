using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

internal static class ClusterParticipant
{
    private sealed record Summary(string? Text, double? InitialLoss, double? Loss, long Sent, long Received, int DirectLinks,
        LinkSample[]? Paths = null, GenerationUsage? Usage = null);
    internal static async Task<int> RunAsync(IConfiguration config, ComputeOptions options, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("A Windows AppContainer is required for Hub jobs.");
        using var broker = await ProviderConnection.OpenAsync(options, ct);
        await using var control = await broker.ControlAsync(ct);
        var self = (await control.ReceiveAsync(ClusterProtocol.ControlBytes, ct)).Read<WorkerAssignment>(MessageKind.Assignment);
        var job = self.Job;
        job.ValidatePurpose();
        job.Model.Validate();
        if (job.Model.Config.Hybrid?.Feedback != null && (job.Workload.Frames != job.MaxNewTokens ||
            self.Stop != null || job.Epochs != 0 || job.Resume || job.DatasetBytes != 0))
            throw new InvalidDataException("Invalid codebook job.");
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
                job.MaximumOutputSteps() > 8192) ||
            job.Epochs > 0 && !job.Workload.Training || job.Epochs == 0 && job.MaxNewTokens is < 1 or > 8192 ||
            self.Index != 0 && self.Prompt != null || self.StartupSeconds is < 1 or > 86400 ||
            self.WorkSeconds is < 1 or > 604800 || self.IdleSeconds is < 1 or > 3600 ||
            self.WeightReadSeconds < 0 || self.WeightReadSeconds > self.WorkSeconds ||
            self.WeightReadSeconds > 0 && (!self.Job.Workload.PhaseWeights || self.Job.Epochs > 0))
            throw new InvalidDataException("This assignment exceeds provider limits.");
        long memory = options.MemoryCeilingMiB * 1048576L;
        var definition = self.Definition;
        definition.Validate(memory);
        string[]? mediaText = null;
        int[]? windows = null;
        var root = config["cache"] ?? TensorCache.ProviderRoot;
        long codes = job.Workload.LeaderCodeFileBytes(job.Model.Config.Shape);
        long stageScratch = checked(PipelinePlanner.AttentionFileBytes(job.Model.Config.Shape, job.Workload, definition.Layers)
            + PipelinePlanner.AdapterSpoolBytes(job.Model.Config.Shape, job.Workload, definition.Layers));
        long scratch = checked(stageScratch + (self.Index == 0
            ? job.Workload.LeaderScratchBytes + job.Workload.LeaderMediaFileBytes + codes : 0));
        var tokenizerBytes = self.Index == 0 ? job.Workload.LeaderTokenizerFileBytes : 0;
        long localLimit = (long)options.WeightCacheMiB << 20;
        if (job.Workload.PhaseWeights != self.StorageLimitBytes.HasValue ||
            self.StorageLimitBytes is { } reserved && (reserved > localLimit ||
                reserved < PipelinePlanner.DiskBytes(job.Model.Config.Shape, job.Workload, definition.Layers)))
            throw new InvalidDataException("Invalid disk reservation for this worker.");
        var capacity = checked((self.StorageLimitBytes ?? localLimit) - scratch - tokenizerBytes);
        if (capacity <= 0) throw new InvalidDataException("Inputs exceed the provider storage limit.");
        // The assignment caps the private archive. The directory is exclusively
        // locked and can retain verified copies up to the provider's actual quota.
        using var cache = new TensorCache(root, checked(localLimit - scratch - tokenizerBytes));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(self.StartupSeconds));
        var token = lifetime.Token;
        using var hub = new HubClient();
        HubTransfer? transfer = null;
        HubPhases? phases = null;
        string? jobDirectory = null;
        async Task<DecoderInputs> StageInputsAsync(string directory, CancellationToken cancellation)
        {
            jobDirectory = directory;
            // Redeem short-lived activation URLs directly in the private job directory, before contacting the Hub.
            MediaInput[]? media = null;
            if (self.Index == 0 && job.Workload.LeaderMediaFileBytes > 0)
            {
                if (new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace < checked(scratch + tokenizerBytes))
                    throw new IOException("Insufficient disk space for projected inputs.");
                (mediaText, media) = await broker.LoadMediaAsync(control, self, directory, cancellation);
                if (job.Model.Config.CrossAttention != null)
                    windows = ConditionalGeneration.Windows(job, media, mediaText);
            }
            var manifest = await cache.ManifestAsync(hub, job.Model, definition, cancellation);
            var tokenizerPath = self.Index == 0 ? await cache.FetchTokenizerAsync(hub, job.Model, cancellation) : null;
            long start = Stopwatch.GetTimestamp();
            long reserve = checked(stageScratch + (self.Index == 0 ? job.Workload.LeaderScratchBytes + tokenizerBytes + codes : 0));
            IsolatedPhases? source = null;
            if (job.Workload.PhaseWeights)
            {
                phases = await cache.OpenPhasesAsync(hub, manifest, memory, directory, cancellation,
                    reserveBytes: reserve, archiveCapacity: capacity);
                source = new(phases.Capacity, phases.Count, phases.LoadAsync);
                // The worker is assigned the complete layer range, including the deferred groups.
                transfer = phases.Transfer with
                {
                    AssignedBytes = manifest.Weights.Sum(w => w.Slice.Length),
                    Tensors = manifest.Weights.Length
                };
            }
            else transfer = await cache.StageHubAsync(hub, manifest, memory, directory, cancellation, reserveBytes: reserve);
            double fetchMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            NodeApplication.Write(new { phase = "weights", percent = 9, self.Index, first = definition.Layers.Start,
                count = definition.Layers.Count, transfer, fetchMs });
            return new(tokenizerPath, media, source);
        }
        await using var local = await DecoderSession.StartAsync(options, definition, StageInputsAsync, token);
        if (transfer == null || jobDirectory == null) throw new InvalidDataException("The private weight archive is missing.");
        var tokenizer = local.Tokenizer;
        int[][] tokens = [];
        using var training = self.Index == 0 && job.Epochs > 0 ? new TrainingCorpus(job, root) : null;
        int total = 0;
        if (tokenizer != null)
        {
            if (training == null)
            {
                var inputs = mediaText ??
                    TrainingText.Inline(self.Prompt ?? throw new InvalidDataException("A prompt is required."), job.JsonLines);
                tokens = inputs.Take(job.SequenceCount + 1).Select(tokenizer.Encode).ToArray();
                mediaText = null;
                if (tokens.Length != job.SequenceCount ||
                    tokens.Any(t => t.Length < 1 || t.Length > job.Workload.ContextTokens))
                    throw new InvalidDataException("The prompts exceed the model context or differ from the batch.");
                total = job.MaximumOutputSteps();
            }
            else
            {
                if (job.DatasetBytes > 0) await broker.LoadDatasetAsync(control, self, tokenizer, training, token);
                else training.Inline(self.Prompt ?? throw new InvalidDataException("A dataset is required."), tokenizer, token);
                total = training.Steps;
            }
        }
        int startVersion = job.Resume ? await broker.RestoreAsync(control, self, local, jobDirectory, token) : 0;
        var stage = new MeasuredStage(local.Stage, startVersion);
        var ready = new WorkerReady(transfer.AssignedBytes, transfer.DownloadedBytes, transfer.Tensors,
            local.Initial.WorkingSet, local.ProcessId, startVersion, total)
        {
            InputPositions = training?.Positions ?? tokens.Select((t, i) => (long)t.Length * (windows?[i] ?? 1)).Sum()
        };
        await control.SendJsonAsync(MessageKind.Ready, ready, token);
        (await control.ReceiveAsync(256, token)).Ensure(MessageKind.Begin);
        lifetime.CancelAfter(TimeSpan.FromSeconds(self.WorkSeconds));
        var result = self.Index == 0
            ? await LeadAsync(broker, control, self, stage, tokenizer!, tokens, windows, training, total, local.OpenCodes, token)
            : await FollowAsync(broker, self, stage, token);
        string? sha = null;
        long bytes = 0;
        byte[]? layerHashes = null;
        if (job.Epochs > 0 && stage.Version <= startVersion) throw new InvalidOperationException("No adapter update.");
        if (TensorTraining.OwnsCheckpoint(definition))
        {
            bytes = new AdapterCheckpoint(self.Definition).Length;
            var digests = await broker.UploadAsync(control, local, stage.Version, bytes, token);
            layerHashes = digests.LayerHashes;
            sha = digests.Sha256;
        }

        var statistics = await local.StatisticsAsync(token);
        var report = new WorkerResult(self.Index, stage.Version, statistics.ActiveTicks, stage.Calls, result.Sent,
            result.Received, stage.Positions, result.Text, result.InitialLoss, result.Loss, sha, bytes, result.DirectLinks,
            result.Paths, result.Usage, statistics.Accelerator);
        if (phases != null)
        {
            var traffic = phases.Transfer;
            report = report with { CumulativeWeightBytes = traffic.DownloadedBytes };
            NodeApplication.Write(new { phase = "weight-groups", self.Index, phases.Count, phases.Capacity, traffic });
        }
        // Full-file integrity is retained for old snapshots and for exceptional layer
        // counts whose additional hashes would exceed the negotiated control frame.
        if (layerHashes != null)
        {
            var packed = JsonSerializer.SerializeToUtf8Bytes(report with { AdapterLayerHashes = layerHashes },
                JsonSerializerOptions.Web);
            if (packed.Length <= ClusterProtocol.ReportBytes)
                await control.SendAsync(MessageKind.Completed, packed, token);
            else await control.SendJsonAsync(MessageKind.Completed, report, token);
        }
        else await control.SendJsonAsync(MessageKind.Completed, report, token);
        (await control.ReceiveAsync(64, token)).Ensure(MessageKind.Accepted);
        // Calibration goes only to the local desktop, never to the requester or the payment report.
        NodeApplication.Write(new { phase = "committed", percent = 100, self.Index, stage.Version, stage.Positions,
            stage.Calls, DurationTicks = statistics.ActiveTicks, result.Sent, result.Received, result.DirectLinks,
            report.DirectX, statistics.Projections });
        return 0;
    }

    private static async Task<Summary> FollowAsync(ProviderConnection broker, WorkerAssignment self,
        MeasuredStage stage, CancellationToken ct)
    {
        await using var channel = await broker.LinkAsync(self, self.Index, ct);
        var job = self.Job;
        // A leader is another provider, not an administrator. Bound its work with the assigned job.
        long maxPositions = job.Epochs > 0
            ? checked((long)job.MaxTrainingSteps * job.SequencesPerStep * job.Workload.ChunkTokens * stage.RowsPerPosition)
            : checked(job.MaximumGenerationPositions() * stage.RowsPerPosition);
        int projections = stage.Definition.Layers.Slice is { TokenCount: > 0 } ? job.MaximumOutputSteps() : 0;
        long maxCalls = job.Epochs > 0 && !job.TensorParallel ? (long)job.MaxTrainingSteps * (3 * job.SequencesPerStep + 4) + 4 :
            job.MaximumPeerCalls(stage.Definition.Layers);
        long sourceCalls = job.SourceCalls(), sourceRows = job.SourcePositions();
        int sourceWindow = 0, nextRow = 0;
        while (true)
        {
            var frame = await channel.ReceiveAsync(job.FrameLimit, ct);
            if (frame.Kind == MessageKind.Finish) break;
            frame.Ensure(MessageKind.Execute);
            var request = DecoderCodec.ReadRequest(frame.Body, job.FrameLimit);
            if (request.Op == DecoderOp.Source)
            {
                if (sourceCalls-- <= 0 || request.Tokens != null || request.Activations is not { Length: > 0 } rows ||
                    rows.Length > (long)job.Workload.ChunkTokens * job.Model.Config.HiddenSize ||
                    rows.Length % job.Model.Config.HiddenSize != 0 ||
                    (sourceRows -= rows.Length / job.Model.Config.HiddenSize) < 0)
                    throw new InvalidDataException("Unexpected encoder transfer.");
                if (sourceWindow >= job.SourceWindows || request.Position != nextRow)
                    throw new InvalidDataException("Unexpected encoder window.");
                int length = job.SourceRowsByWindow?[sourceWindow] ?? job.Model.Config.CrossAttention!.SourceRows;
                int take = Math.Min(job.Workload.ChunkTokens, length - nextRow);
                if (rows.Length / job.Model.Config.HiddenSize != take)
                    throw new InvalidDataException("Unexpected encoder chunk.");
                if ((nextRow += take) == length) { nextRow = 0; sourceWindow++; }
            }
            int count = DecoderPayload.ValidateFollower(stage.Definition, request);
            if (request.Op == DecoderOp.TensorProject)
            {
                if (projections-- < 1) throw new InvalidDataException("Too many vocabulary projections.");
                count = 0;
            }
            if (stage.Calls >= maxCalls || request.Op is DecoderOp.Snapshot or DecoderOp.Restore ||
                job.TensorParallel && request.Version != stage.Version ||
                stage.Rows + count > maxPositions ||
                job.Epochs == 0 && request.Op is not (DecoderOp.Decode or DecoderOp.Revisit or DecoderOp.Release or DecoderOp.Source or
                    DecoderOp.TensorAttention or DecoderOp.TensorCrossAttention or DecoderOp.TensorFeedForward or
                    DecoderOp.TensorProject or DecoderOp.TensorStateParameters or DecoderOp.TensorStateStep) ||
                job.Epochs > 0 && request.Op is DecoderOp.Decode or DecoderOp.Revisit or DecoderOp.Project or DecoderOp.Source ||
                request.Op == DecoderOp.Commit && (request.StepSize <= 0 || request.StepSize > job.LearningRate))
                throw new InvalidDataException("Operation outside the assignment.");
            var start = Stopwatch.GetTimestamp();
            var reply = await stage.RunAsync(request, ct);
            if (reply.LookupRows != null && (job.TensorParallel || stage.Definition.Last ||
                stage.Definition.Config.Latent?.Shared(stage.Definition.Layers.End) != true) || reply.RotaryPositions != null)
                throw new InvalidDataException("Unexpected side data from a follower.");
            float workMs = (float)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await DecoderCodec.SendReplyAsync(channel, reply, workMs, job.Workload.WeightBytes == 2, ct);
        }
        return new(null, null, null, channel.SentBytes, channel.ReceivedBytes, channel is SocketChannel ? 0 : 1);
    }

    private static async Task<Summary> LeadAsync(ProviderConnection broker, IMessageChannel control, WorkerAssignment self,
        MeasuredStage stage, IDecoderTokenizer tokenizer, int[][] ids, int[]? windows, TrainingCorpus? training, int total,
        Func<int, int, FileStream> openCodes, CancellationToken ct)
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
        else if (windows != null)
            (text, usage) = await ConditionalGeneration.RunAsync(pipeline, job, tokenizer, ids, windows, ProgressAsync, ct);
        else if (job.Model.Config.Hybrid?.Feedback != null)
            usage = await CodebookGeneration.RunAsync(pipeline, job, ids, openCodes, broker, control, ProgressAsync, ct);
        else
        {
            var outputs = Array.ConvertAll(ids, _ => new CompletionText(job.MaxNewTokens, self.Stop, tokenizer.Decode));
            var finish = new string[outputs.Length];
            int completed = 0;
            bool Stop(int row, int id) => outputs[row].Append(id, job.Model.Config.IsEnd(id));
            string Render(string value) => job.Workload.LeaderMediaFileBytes > 0 ? value.Trim() : value;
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
                    var partial = Render(output.StreamingPrefix(item.Final));
                    await ProgressAsync(new("inference", completed, total, stage.Version,
                        Text: partial.Length <= 16384 ? partial : null), item.Final);
                }
            }
            if (job.JsonLines && completed != total || finish.Any(reason => reason == null))
                throw new InvalidDataException("Incomplete prompt batch.");
            usage = new(ids.Sum(input => input.Length), Array.ConvertAll(outputs, x => x.Count), finish,
                Array.ConvertAll(ids, x => x.Length), Array.ConvertAll(outputs, x => x.EndTokenId));
            text = job.JsonLines ? System.Text.Json.JsonSerializer.Serialize(outputs.Select(s => Render(s.Text))) :
                Render(outputs[0].Text);
        }
        return new(text, first, last, channels.Sum(c => c.SentBytes), channels.Sum(c => c.ReceivedBytes),
            channels.Count(c => c is not SocketChannel), parts.Select(p => p.Statistics).ToArray(), usage);
    }
}
