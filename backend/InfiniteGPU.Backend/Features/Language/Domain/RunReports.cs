using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Validate the whole pipeline before passing any provider receipt to the financial transaction.</summary>
internal static class RunReports
{
    internal static void CheckReady(ReservedMember member, WorkerReady ready)
    {
        var job = member.Assignment.Job;
        var stage = member.Assignment.Definition;
        // Mixed safetensors, packed experts and block-quantized GGUF have different physical
        // sizes for the same logical shape. Use the same exact range as admission and staging.
        var shape = job.Model.Config.Shape;
        int tensors = WeightLayout.ForStage(shape, stage.Layers, stage.Workload.ReturnToEmbedding).Count();
        long bytes = PipelinePlanner.StoredBytes(shape, stage.Workload, stage.Layers);
        if (stage.Workload.PhaseWeights != member.Assignment.StorageLimitBytes.HasValue ||
            member.Assignment.StorageLimitBytes is { } reserved && reserved < PipelinePlanner.DiskBytes(shape, stage.Workload, stage.Layers) ||
            ready.Tensors != tensors || ready.AssignedBytes != bytes ||
            ready.DownloadedBytes < 0 || ready.DownloadedBytes > ready.AssignedBytes || ready.InitialVersion < 0 ||
            job.Resume != (ready.InitialVersion > 0) || ready.WorkingSet <= 0 ||
            member.Assignment.Index == 0 && job.Model.Config.CrossAttention is { } cross &&
                ready.InputPositions != (long)cross.PrefixTokens * job.SourceWindows ||
            member.Assignment.Index == 0 && (job.Epochs > 0
                ? ready.TotalSteps < job.Epochs || ready.TotalSteps > job.MaxTrainingSteps
                : ready.TotalSteps != job.MaximumOutputSteps()))
            throw new InvalidDataException("Worker is not ready for the reserved stage.");
    }

    internal static void Check(ReservedMember member, WorkerReady ready, WorkerResult result, int work, double seconds)
    {
        var job = member.Assignment.Job;
        int peers = job.Layers.Length;
        var leader = result.Index == 0;
        var training = job.Epochs > 0;
        if (job.Workload.PhaseWeights != result.CumulativeWeightBytes.HasValue ||
            result.CumulativeWeightBytes < ready.DownloadedBytes)
            throw new InvalidDataException("Inconsistent weight transfer counters.");
        // Local acceleration is telemetry only. It never turns a CPU reservation into a GPU charge.
        if (result.DirectX is { } gpu &&
            (gpu.ForwardCalls is < 0 or > 1000000000000 || gpu.BackwardCalls is < 0 or > 1000000000000 ||
             gpu.MatrixBytes < 0 || gpu.MatrixBytes > gpu.ReservedBytes || gpu.ReservedBytes > (128L << 30) ||
             !training && gpu.BackwardCalls != 0 || gpu.MatrixBytes == 0 && (gpu.ForwardCalls > 0 || gpu.BackwardCalls > 0)))
            throw new InvalidDataException("Invalid GPU projection counters.");
        if (result.Index != member.Assignment.Index || result.DurationTicks < 1 || result.Calls < 1 ||
            !training && result.AdapterLayerHashes != null ||
            TimeSpan.FromTicks(result.DurationTicks).TotalSeconds > seconds + 0.1 ||
            result.SentBytes < 0 || result.ReceivedBytes < 0 || result.DirectLinks < 0 ||
            result.DirectLinks > (leader ? peers - 1 : 1) ||
            result.Version != checked(ready.InitialVersion + (training ? work : 0)) ||
            result.TokenCount < 1 || result.Calls < (training ? work :
                (result.TokenCount - 1) / job.Workload.ChunkTokens + 1) ||
            (training ? result.TokenCount > (long)work * job.SequencesPerStep * job.Workload.ChunkTokens :
                result.TokenCount > job.MaximumGenerationPositions()) || !leader && result.Text != null)
            throw new InvalidDataException("Inconsistent execution receipt.");
        if (leader && !training && result.Usage == null)
            throw new InvalidDataException("A generation receipt is required.");
        if (result.Usage is { } usage)
        {
            if (training || !leader || usage.PromptTokens < job.DecoderSequences ||
                usage.GeneratedTokens?.Length != job.DecoderSequences || usage.FinishReasons?.Length != job.DecoderSequences ||
                usage.GeneratedTokens.Any(n => n < 1 || n > job.MaxNewTokens) ||
                usage.FinishReasons.Any(reason => reason is not ("stop" or "length")) ||
                GenerationWork.Measure(job, usage).Positions != result.TokenCount)
                throw new InvalidDataException("Invalid generation counters.");
            CheckTermination(member, usage);
        }
        if (training && !TensorTraining.OwnsCheckpoint(member.Assignment.Definition))
        {
            if (result.AdapterSha256 != null || result.AdapterBytes != 0 || result.AdapterLayerHashes != null ||
                result.Loss != null || result.InitialLoss != null || result.Text != null)
                throw new InvalidDataException("A tensor follower cannot publish another checkpoint.");
        }
        else if (training)
        {
            if (result.AdapterSha256 is not { Length: 64 } || !result.AdapterSha256.All(char.IsAsciiHexDigit) ||
                result.Text != null || result.AdapterBytes != new AdapterCheckpoint(member.Assignment.Definition).Length ||
                result.AdapterLayerHashes is { } hashes && hashes.Length != (long)member.Assignment.Definition.Layers.Count * SHA256.HashSizeInBytes ||
                leader && (!ValidLoss(result.InitialLoss) || !ValidLoss(result.Loss)))
                throw new InvalidDataException("Invalid checkpoint receipt.");
        }
        else if (job.Model.Config.Hybrid?.Feedback != null)
        {
            if (result.AdapterSha256 != null || result.AdapterBytes != 0 || result.Text != null)
                throw new InvalidDataException("A code predictor cannot return text or adapters.");
        }
        else if (result.AdapterSha256 != null || result.AdapterBytes != 0 ||
                 leader && (result.Text == null || Encoding.UTF8.GetByteCount(result.Text) > 65536))
            throw new InvalidDataException("Invalid decoder output.");
        else if (leader && job.JsonLines)
        {
            try
            {
                using var doc = JsonDocument.Parse(result.Text!, new JsonDocumentOptions { MaxDepth = 2 });
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != job.SequenceCount)
                    throw new InvalidDataException("Missing batch output.");
                foreach (var sequence in doc.RootElement.EnumerateArray())
                {
                    if (sequence.ValueKind != JsonValueKind.String || sequence.GetString() is not { } text ||
                        member.Assignment.Stop?.Any(marker => text.Contains(marker, StringComparison.Ordinal)) == true)
                        throw new InvalidDataException("Invalid batch sequence.");
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new InvalidDataException("Invalid batch output.", ex);
            }
        }
    }

    private static void CheckTermination(ReservedMember member, GenerationUsage usage)
    {
        var assignment = member.Assignment;
        var job = assignment.Job;
        var prompts = usage.PromptTokensBySequence;
        // A /v1 leader must prove the exact number of prompt chunks and final tokens. Only
        // historical desktop jobs may omit both arrays and use the legacy group bounds.
        if (member.ApiCompletion && prompts == null || (prompts == null) != (usage.EndTokenIds == null) ||
            prompts != null && (prompts.Length != job.DecoderSequences || prompts.Sum(p => (long)p) != usage.PromptTokens) ||
            usage.EndTokenIds != null && usage.EndTokenIds.Length != job.DecoderSequences)
            throw new InvalidDataException("Inconsistent sequence counters.");
        int item = 0, windows = 0, remaining = 0;
        for (int i = 0; i < job.DecoderSequences; ++i)
        {
            // Older workers lack per-row lengths. They had to reserve the full continuation
            // for every row so only an exact requested length was possible in that format.
            int prompt = prompts?[i] ?? (job.DecoderSequences == 1 ? usage.PromptTokens : 1);
            if (prompt < 1 || prompt > job.Workload.ContextTokens)
                throw new InvalidDataException("Invalid prompt length.");
            int limit = Math.Min(job.MaxNewTokens, job.Workload.ContextTokens - prompt + 1);
            int? end = usage.EndTokenIds?[i];
            if (job.WindowsByItem is { } counts)
            {
                if (windows == 0)
                {
                    remaining = job.MaxNewTokens;
                    windows = counts[item++];
                }
                limit = Math.Min(limit, SourceLayout.OutputTokens(remaining, windows--));
                remaining -= usage.GeneratedTokens[i] - (end.HasValue ? 1 : 0);
            }
            bool stopped = usage.FinishReasons[i] == "stop";
            bool eos = end is int token && (job.Model.Config.Hybrid?.Feedback is { } feedback
                ? token == feedback.Codes.Eos : job.Model.Config.IsEnd(token));
            if (usage.GeneratedTokens[i] > limit || !stopped && usage.GeneratedTokens[i] != limit ||
                end.HasValue && (!stopped || !eos) ||
                prompts != null && stopped && !end.HasValue && assignment.Stop is not { Count: > 0 })
                throw new InvalidDataException("Invalid termination condition.");
        }
    }

    internal static bool ValidLoss(double? value) => value.HasValue && double.IsFinite(value.Value) && value >= 0;

    internal static SubmitResultDto Create(ReservedMember member, WorkerReady ready, WorkerResult result, DateTime now,
        IReadOnlyList<CodebookReceipt>? codes = null)
    {
        var assignment = member.Assignment;
        var outputs = new List<object>(2)
        {
            new
            {
                tensorName = "stage", payloadType = "Json",
                payload = JsonSerializer.Serialize(new
                {
                    result.Index, result.Version, result.Loss, result.InitialLoss, result.TokenCount, result.DirectLinks,
                    lossScope = assignment.Job.Epochs > 0 ? "epoch-token-weighted" : null,
                    assignment.Job.Epochs, assignment.Job.SequencesPerStep, assignment.Job.Workload.ConcurrentSequences,
                    assignment.Job.SequenceCount, result.Usage, result.DirectX,
                    precision = assignment.Job.Workload.WeightBytes == 2 ? "bfloat16" : "float32",
                    ready.AssignedBytes, DownloadedBytes = result.CumulativeWeightBytes ?? ready.DownloadedBytes,
                    result.SentBytes, result.ReceivedBytes, result.Calls,
                    firstLayer = assignment.Definition.Layers.Start, layerCount = assignment.Definition.Layers.Count,
                    totalLayers = assignment.Job.Model.Config.NumHiddenLayers, model = assignment.Job.Model.Repository,
                    revision = assignment.Job.Model.Commit
                }, JsonSerializerOptions.Web)
            }
        };
        if (TensorTraining.OwnsCheckpoint(assignment.Definition))
            outputs.Add(new { tensorName = "adapter", payloadType = "Binary", format = "safetensors",
                fileUrl = ArtifactReference.Create(assignment.Job.TaskId, assignment.SubtaskId,
                    TaskUploadFileType.Output, "adapter", "safetensors"), sha256 = result.AdapterSha256,
                bytes = result.AdapterBytes, version = result.Version, layerHashes = result.AdapterLayerHashes });
        else if (result.Index == 0 && codes != null)
        {
            foreach (var file in codes)
            {
                string name = PipelinePartition.OutputName(file.Sequence, codes.Count);
                outputs.Add(new { tensorName = name, payloadType = "Binary", format = "igpa",
                    fileUrl = ArtifactReference.Create(assignment.Job.TaskId, assignment.SubtaskId,
                        TaskUploadFileType.Output, name, "igpa"), sha256 = file.Sha256.ToLowerInvariant(), file.Bytes });
            }
        }
        else if (result.Index == 0 && assignment.Job.JsonLines)
            outputs.Add(new { tensorName = "texts", payloadType = "Json", payload = result.Text });
        else if (result.Index == 0)
            outputs.Add(new { tensorName = "text", payloadType = "Text", payload = result.Text });
        var units = GenerationWork.Units(assignment.Job, result.Usage);
        return new SubmitResultDto
        {
            SubtaskId = assignment.SubtaskId, LeaseId = member.Lease.LeaseId, CompletedAtUtc = now,
            Outputs = outputs, Metrics = new ExecutionMetricsDto
            {
                Device = "cpu", DurationSeconds = TimeSpan.FromTicks(result.DurationTicks).TotalSeconds,
                ComputeSeconds = TimeSpan.FromTicks(result.DurationTicks).TotalSeconds,
                WorkingBytes = Math.Min(ready.AssignedBytes, ready.WorkingSet),
                AcceleratorBytes = result.DirectX is { Recovered: false, ForwardCalls: > 0 } dx
                    ? Math.Min(dx.MatrixBytes, ready.AssignedBytes) : 0,
                InputUnits = codes != null ? 0 : assignment.Job.Epochs > 0 && result.Index == 0
                    ? ready.TotalSteps : units.Input,
                OutputUnits = codes != null ? 0 : units.Output,
                MemoryGBytes = Math.Min(member.Ram, ready.AssignedBytes) / 1073741824d
            }
        };
    }
}
