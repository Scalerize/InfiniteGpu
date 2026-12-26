using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Shared memory and wire limits for tokenized prompts and projected encoder inputs.</summary>
internal static class DecoderWorkload
{
    internal static bool NativeBfloat16(DecoderConfig config) => (config.Dtype ?? config.TorchDtype) == "bfloat16";

    internal static int Precision(DecoderConfig model, string precision, LanguageOptions policy)
    {
        bool native = NativeBfloat16(model);
        if (!native && precision == "bfloat16")
            throw new ArgumentException("BF16 execution requires BF16 source weights.");
        return precision == "bfloat16" || precision == "auto" && native &&
            PipelinePlanner.ModelBytes(model.Shape, model.SourceWeightBytes) >= (long)policy.PreferNativeBfloat16MiB << 20 ? 2 : 4;
    }

    internal static Workload Create(HubRevision model, LanguageOptions policy, int context, int concurrency,
        int weightBytes, int frames, int rank = 0, bool training = false, long scratch = 0, long mediaBytes = 0)
    {
        var shape = model.Config.Shape;
        long row = DecoderPayload.MaximumRowBytes(shape, mediaBytes > 0);
        if (!training && model.HasTensorRanges && TensorSelection.For(shape) != null)
        {
            long partial = DecoderPayload.MaximumRowBytes(shape, mediaBytes > 0, context);
            if (partial <= policy.FrameBytes - DecoderPayload.FrameOverhead) row = Math.Max(row, partial);
        }
        int chunk = (int)Math.Min(Math.Min(context, policy.ChunkTokens), (policy.FrameBytes - DecoderPayload.FrameOverhead) / row);
        if (chunk <= 0) throw new ArgumentException("One activation exceeds the configured frame limit.");
        return new Workload(context, chunk, ConcurrentSequences: concurrency, AdapterRank: rank, WeightBytes: weightBytes,
            ReturnToEmbedding: shape.Tied, Frames: frames, SourceWeightBytes: model.Config.SourceWeightBytes,
            InferenceOnly: !training && rank > 0, LeaderScratchBytes: scratch,
            MatrixWorkspaceBytes: weightBytes != 4 || policy.MatrixRelativeTolerance <= 0 ? 0 :
                MatrixShape.DecoderBytes(shape, chunk, (long)policy.MatrixWorkspaceMiB << 20, training),
            MatrixRelativeTolerance: policy.MatrixRelativeTolerance, RuntimeBytes: (long)policy.RuntimeMiB << 20)
            { LeaderMediaFileBytes = mediaBytes, TrainingOnly = training }
            .WithTokenizer(model.VocabularyBytes, policy.VocabularyExpansion);
    }
}
