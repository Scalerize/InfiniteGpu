using InfiniteGPU.Compute.Cluster;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>One verified matrix per sequence. The broker derives object names from the reserved
/// leader and the next index. It never accepts a path or a destination from the worker.</summary>
internal sealed class CodebookTransfers(ClusterJob job)
{
    private readonly List<CodebookReceipt> _receipts = new(job.SequenceCount);

    internal IReadOnlyList<CodebookReceipt> Receipts => _receipts;

    internal ArtifactAddress Next(Guid leader)
    {
        if (job.Model.Config.Hybrid?.Feedback == null || job.Epochs != 0 || _receipts.Count >= job.SequenceCount)
            throw new InvalidDataException("Unexpected codebook upload.");
        return new(job.TaskId, leader, TaskUploadFileType.Output,
            PipelinePartition.OutputName(_receipts.Count, job.SequenceCount), "igpa");
    }

    internal void Record(CodebookReceipt file)
    {
        var head = job.Model.Config.Hybrid?.Feedback;
        if (head == null || _receipts.Count >= job.SequenceCount || file.Sequence != _receipts.Count ||
            file.Frames < 1 || file.Frames > Math.Min(job.MaxNewTokens, head.MaxFrames) ||
            file.Bytes != CodebookReceipt.Size(file.Frames, head.Codes.Codebooks) ||
            file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid codebook receipt.");
        _receipts.Add(file);
    }

    internal void Check(WorkerResult result)
    {
        if (result.Index != 0 || result.Text != null || _receipts.Count != job.SequenceCount ||
            result.Usage is not { EndTokenIds: { } end } usage || end.Length != _receipts.Count ||
            usage.GeneratedTokens.Length != _receipts.Count)
            throw new InvalidDataException("Missing codebook output.");
        foreach (var file in _receipts)
        {
            int eos = end[file.Sequence].HasValue ? 1 : 0;
            if (file.Frames != usage.GeneratedTokens[file.Sequence] - eos)
                throw new InvalidDataException("Unexpected audio frame count.");
        }
    }
}
