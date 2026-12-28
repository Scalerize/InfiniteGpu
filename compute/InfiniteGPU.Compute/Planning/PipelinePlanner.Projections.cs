using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // Match ProjectionRuntime.Open. A different precision, a streamed layer, or a
    // missing gradient measurement keeps the original memory-bandwidth estimate.
    private static WorkerOffer[]? ProjectionRates(TransformerShape model, Workload job,
        PlacementOptions options, IReadOnlyList<WorkerOffer> offers)
    {
        if (job.StreamWeights) return null;
        WorkerOffer[]? adjusted = null;
        int width = ProjectionTimingsDto.ProbeWidth(model.Width);
        int rows = ProjectionTimingsDto.ProbeRows(job.ChunkTokens);
        if (model.Width < width / 4 || model.Expansion > 16 * width) return null;

        for (int i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            if (offer.ProjectionTimings is not { Valid: true } timing || timing.Width != width ||
                timing.WeightBytes != job.WeightBytes || timing.Rows != rows) continue;
            bool device = offer.CanProject(job.RuntimeBytes);
            double Time(ProjectionTiming value) => device
                ? Math.Min(value.Cpu, value.Warm + value.SetupTicks(job.Frames)) : value.Cpu;
            double ticks;
            if (job.Training)
            {
                if (timing.Backward is not { } reverse) continue;
                // The existing training model budgets three projection passes per chunk,
                // including the forward replay. Adapter updates remain entirely on CPU.
                ticks = 2 * Time(timing.Forward) + Time(reverse);
            }
            else
            {
                // A prompt chunk and an autoregressive token use different GPU dispatches.
                long frames = options.Frames(job, model);
                long single = Math.Min(frames, (job.Frames - 1L) * options.InferenceSequences +
                    (options.EstimatedInputTokens <= 3 ? options.InferenceSequences : 0));
                ticks = (Time(timing.Forward) * (frames - single) + Time(timing.Single) * single) / frames;
            }

            // Express the observed cost in the units already used by both search algorithms.
            // No changes to transport, storage, admission, memory limits or the agreed price.
            double rate = job.ProjectionBytes * width * width * TimeSpan.TicksPerSecond / ticks;
            if (!double.IsFinite(rate) || rate <= 0) continue;
            adjusted ??= offers.ToArray();
            adjusted[i] = offer with { ComputeBytesPerSecond = rate };
        }
        return adjusted;
    }
}
