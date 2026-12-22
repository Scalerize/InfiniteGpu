using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Validate the whole pipeline before passing any provider receipt to the financial transaction.</summary>
internal static class RunReports
{
    internal static void CheckReady(ReservedMember member, WorkerReady ready)
    {
        var job = member.Assignment.Job;
        var stage = member.Assignment.Definition;
        var expected = InfiniteGPU.Compute.Models.WeightLayout.ForStage(job.Model.Config.Shape, stage.Layers,
            stage.Workload.ReturnToEmbedding).ToArray();
        long elements = expected.Sum(x => x.Elements);
        if (ready.Tensors != expected.Length || ready.AssignedBytes < elements * 2 || ready.AssignedBytes > elements * 4 ||
            ready.DownloadedBytes < 0 || ready.DownloadedBytes > ready.AssignedBytes || ready.InitialVersion < 0 ||
            !job.Resume && ready.InitialVersion != 0 || ready.WorkingSet <= 0 ||
            member.Assignment.Index == 0 && (job.Epochs > 0
                ? ready.TotalSteps < job.Epochs || ready.TotalSteps > job.MaxTrainingSteps
                : ready.TotalSteps != checked(job.MaxNewTokens * job.SequenceCount)))
            throw new InvalidDataException("Worker is not ready for the reserved stage.");
    }

    internal static void Check(ReservedMember member, WorkerReady ready, WorkerResult result, int work, double seconds)
    {
        var job = member.Assignment.Job;
        int peers = job.Layers.Length;
        var leader = result.Index == 0;
        var training = job.Epochs > 0;
        // Local acceleration is telemetry only. It never turns a CPU reservation into a GPU charge.
        if (result.DirectX is { } gpu &&
            (gpu.ForwardCalls is < 0 or > 1000000000000 || gpu.BackwardCalls is < 0 or > 1000000000000 ||
             gpu.MatrixBytes < 0 || gpu.MatrixBytes > gpu.ReservedBytes || gpu.ReservedBytes > (128L << 30) ||
             !training && gpu.BackwardCalls != 0 || gpu.MatrixBytes == 0 && (gpu.ForwardCalls > 0 || gpu.BackwardCalls > 0)))
            throw new InvalidDataException("Invalid GPU projection counters.");
        if (result.Index != member.Assignment.Index || result.DurationTicks < 1 || result.Calls < 1 ||
            TimeSpan.FromTicks(result.DurationTicks).TotalSeconds > seconds + 0.1 ||
            result.SentBytes < 0 || result.ReceivedBytes < 0 || result.DirectLinks < 0 ||
            result.DirectLinks > (leader ? peers - 1 : 1) ||
            result.Version != checked(ready.InitialVersion + (training ? work : 0)) ||
            result.TokenCount < 1 || result.Calls < (training ? work :
                (result.TokenCount - 1) / job.Workload.ChunkTokens + 1) ||
            (training ? result.TokenCount > (long)work * job.SequencesPerStep * job.Workload.ChunkTokens :
                result.TokenCount > (long)job.Workload.ContextTokens * job.SequenceCount) || !leader && result.Text != null)
            throw new InvalidDataException("Inconsistent execution receipt.");
        if (leader && !training && result.Usage == null)
            throw new InvalidDataException("A generation receipt is required.");
        if (result.Usage is { } usage)
        {
            if (training || !leader || usage.PromptTokens < job.SequenceCount ||
                usage.GeneratedTokens?.Length != job.SequenceCount || usage.FinishReasons?.Length != job.SequenceCount ||
                usage.GeneratedTokens.Any(n => n < 1 || n > job.MaxNewTokens) ||
                usage.FinishReasons.Any(reason => reason is not ("stop" or "length")) ||
                usage.PromptTokens + (long)usage.GeneratedTokens.Sum() - job.SequenceCount != result.TokenCount)
                throw new InvalidDataException("Invalid generation counters.");
            CheckTermination(member, usage);
        }
        if (training)
        {
            if (result.AdapterSha256 is not { Length: 64 } || !result.AdapterSha256.All(char.IsAsciiHexDigit) ||
                result.Text != null || result.AdapterBytes < 1 || result.AdapterBytes > 1073741824 ||
                leader && (!ValidLoss(result.InitialLoss) || !ValidLoss(result.Loss)))
                throw new InvalidDataException("Invalid checkpoint receipt.");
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
            prompts != null && (prompts.Length != job.SequenceCount || prompts.Sum(p => (long)p) != usage.PromptTokens) ||
            usage.EndTokenIds != null && usage.EndTokenIds.Length != job.SequenceCount)
            throw new InvalidDataException("Inconsistent sequence counters.");
        for (int i = 0; i < job.SequenceCount; ++i)
        {
            // Older workers lack per-row lengths. They had to reserve the full continuation
            // for every row so only an exact requested length was possible in that format.
            int prompt = prompts?[i] ?? (job.SequenceCount == 1 ? usage.PromptTokens : 1);
            if (prompt < 1 || prompt > job.Workload.ContextTokens)
                throw new InvalidDataException("Invalid prompt length.");
            int limit = Math.Min(job.MaxNewTokens, job.Workload.ContextTokens - prompt + 1);
            int? end = usage.EndTokenIds?[i];
            bool stopped = usage.FinishReasons[i] == "stop";
            if (usage.GeneratedTokens[i] > limit || !stopped && usage.GeneratedTokens[i] != limit ||
                end.HasValue && (!stopped || !job.Model.Config.IsEnd(end.Value)) ||
                prompts != null && stopped && !end.HasValue && assignment.Stop is not { Count: > 0 })
                throw new InvalidDataException("Invalid termination condition.");
        }
    }

    internal static bool ValidLoss(double? value) => value.HasValue && double.IsFinite(value.Value) && value >= 0;

    internal static SubmitResultDto Create(ReservedMember member, WorkerReady ready, WorkerResult result, DateTime now)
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
                    ready.AssignedBytes, ready.DownloadedBytes, result.SentBytes, result.ReceivedBytes, result.Calls,
                    firstLayer = assignment.Definition.Layers.Start, layerCount = assignment.Definition.Layers.Count,
                    totalLayers = assignment.Job.Model.Config.NumHiddenLayers, model = assignment.Job.Model.Repository,
                    revision = assignment.Job.Model.Commit
                }, JsonSerializerOptions.Web)
            }
        };
        if (assignment.Job.Epochs > 0)
            outputs.Add(new { tensorName = "adapter", payloadType = "Binary", format = "safetensors",
                fileUrl = ArtifactReference.Create(assignment.Job.TaskId, assignment.SubtaskId,
                    TaskUploadFileType.Output, "adapter", "safetensors"), sha256 = result.AdapterSha256,
                bytes = result.AdapterBytes, version = result.Version });
        else if (result.Index == 0 && assignment.Job.JsonLines)
            outputs.Add(new { tensorName = "texts", payloadType = "Json", payload = result.Text });
        else if (result.Index == 0)
            outputs.Add(new { tensorName = "text", payloadType = "Text", payload = result.Text });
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
                InputUnits = assignment.Job.Epochs > 0 && result.Index == 0 ? ready.TotalSteps : result.Usage?.PromptTokens ?? 0,
                OutputUnits = result.Usage?.GeneratedTokens.Sum() ?? 0,
                MemoryGBytes = Math.Min(member.Ram, ready.AssignedBytes) / 1073741824d
            }
        };
    }
}
