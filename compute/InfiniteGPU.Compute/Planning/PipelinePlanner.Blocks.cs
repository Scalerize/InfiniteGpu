using InfiniteGPU.Compute.Speech;
using FeatureMatrixFile = InfiniteGPU.Compute.Models.FeatureMatrixFile;

namespace InfiniteGPU.Compute.Planning;

public readonly record struct BlockStage(LayerRange Range, long MemoryBytes, long DownloadBytes);

internal sealed class StageLimitException()
    : InvalidOperationException("The plan exceeds TaskLimits:Pipelines:MaxStages.") { }

/// <summary>Peak resident memory is additive for frozen weights, but workspace is reused across blocks.</summary>
public static partial class PipelinePlanner
{
    // Both endpoints carry the same physical tensor. The first use may come after a media encoder.
    internal static BlockFootprint Duplicate(this PipelineLayout layout, int first, int end) =>
        end == layout.Blocks.Length && first <= (layout.CompactTiedStart ?? layout.Network.TiedStart) ? layout.Tied : default;

    public static BlockStage[] PlaceBlocks(PipelineLayout layout, long runtimeBytes, long targetBytes,
        int requested, int maxStages, ReadOnlySpan<long> workspace, bool parallelWindows = false)
    {
        var costs = layout.Blocks;
        if (runtimeBytes < 0 || targetBytes <= 0 || requested < 0 || maxStages < 1 || costs.Length < 1 ||
            costs.Length != workspace.Length || requested > maxStages || requested > costs.Length ||
            layout.Shared.Resident < 0 || layout.Shared.Transfer < 0 || layout.MetadataBytes < 0)
            throw new ArgumentException("Invalid placement parameters.");

        long common = checked(runtimeBytes + layout.Shared.Resident + layout.MetadataBytes);
        long minimum = common, weights = 0, scratch = 0;
        for (int i = 0; i < costs.Length; i++)
        {
            if (costs[i].Resident < 0 || costs[i].Transfer < 0 || workspace[i] < 0)
                throw new ArgumentException("Negative pipeline resource requirement.");
            long resident = costs[i].Resident - layout.Duplicate(i, i + 1).Resident;
            minimum = Math.Max(minimum, checked(common + resident + workspace[i]));
            weights = checked(weights + costs[i].Resident);
            scratch = Math.Max(scratch, workspace[i]);
        }

        // A tied vocabulary is used twice but stored once when both ends share a worker.
        if (layout.Tied != default && requested <= 1)
        {
            long full = checked(common + weights - layout.Tied.Resident + scratch);
            if (requested == 1 || full <= targetBytes)
            {
                long bytes = checked(layout.MetadataBytes + layout.Shared.Transfer + costs.Sum(b => b.Transfer) - layout.Tied.Transfer);
                return [new(new(0, costs.Length), full, bytes)];
            }
        }

        // Target is a scheduling preference. A larger atomic operator advertises its real memory demand.
        int stages = requested != 0 ? requested :
            CountBlocks(layout, workspace, Math.Max(targetBytes, minimum) - common);
        if (stages > maxStages) throw new StageLimitException();
        // Tokenization and reduction are serial. Keep as much computation as possible between these
        // boundaries where different machines can process independent windows concurrently.
        int tail = layout.SerialTail;
        if (parallelWindows && stages >= 2 + tail && costs[0].Transfer + layout.Shared.Transfer > 0 &&
            (tail == 0 || costs[^1].Transfer + layout.Shared.Transfer > 0))
        {
            var middle = PlaceBlocks(layout with { Blocks = costs[1..^tail], Tied = default }, runtimeBytes, targetBytes,
                stages - 1 - tail, maxStages, workspace[1..^tail]);
            if (middle.All(p => p.MemoryBytes <= Math.Max(targetBytes, minimum) && p.DownloadBytes > layout.MetadataBytes))
            {
                var parts = new BlockStage[stages];
                parts[0] = Edge(0, workspace[0]);
                if (tail > 0) parts[^1] = Edge(costs.Length - 1, workspace[^1]);
                for (int i = 0; i < middle.Length; ++i)
                {
                    var item = middle[i];
                    parts[i + 1] = item with { Range = new(item.Range.Start + 1, item.Range.Count) };
                }
                return parts;
            }
        }
        BlockStage Edge(int index, long temporary)
        {
            var duplicate = layout.Duplicate(index, index + 1);
            return new(new(index, 1), checked(common + costs[index].Resident - duplicate.Resident + temporary),
                checked(layout.MetadataBytes + layout.Shared.Transfer + costs[index].Transfer - duplicate.Transfer));
        }

        long lower = minimum - common, upper = checked(weights + scratch);
        while (lower < upper)
        {
            long mid = lower + (upper - lower) / 2;
            if (CountBlocks(layout, workspace, mid) <= stages) upper = mid;
            else lower = mid + 1;
        }

        var plan = new BlockStage[stages];
        int start = 0;
        for (int s = 0; s < stages; s++)
        {
            int end = start;
            BlockFootprint stage = default;
            long peak = 0;
            while (end <= costs.Length - (stages - s))
            {
                var next = stage + costs[end];
                var duplicate = layout.Duplicate(start, end + 1);
                next = new(next.Resident - duplicate.Resident, next.Transfer - duplicate.Transfer);
                long nextPeak = Math.Max(peak, workspace[end]);
                if (next.Resident + nextPeak > upper) break;
                stage = next;
                peak = nextPeak;
                end++;
            }
            if (end == start) throw new InvalidOperationException("Could not place an atomic operator.");
            plan[s] = new(new LayerRange(start, end - start), checked(common + stage.Resident + peak),
                checked(layout.MetadataBytes + layout.Shared.Transfer + stage.Transfer));
            start = end;
        }
        if (start != costs.Length) throw new InvalidOperationException("Incomplete placement.");
        return plan;
    }

    private static int CountBlocks(PipelineLayout layout, ReadOnlySpan<long> workspace, long budget)
    {
        var costs = layout.Blocks;
        long weights = 0, scratch = 0;
        int count = 1, start = 0;
        for (int i = 0; i < costs.Length; i++)
        {
            long resident = costs[i].Resident - layout.Duplicate(start, i + 1).Resident;
            if (weights > budget - resident - Math.Max(scratch, workspace[i]))
            {
                count++;
                start = i;
                resident = costs[i].Resident - layout.Duplicate(start, i + 1).Resident;
                weights = scratch = 0;
            }
            weights += resident;
            scratch = Math.Max(scratch, workspace[i]);
        }
        return count;
    }

    private static long FrameBytes(PipelineNetwork model)
    {
        long elements = model.Vocoder.ElementsPerFrame > 0 ? model.Vocoder.ElementsPerFrame :
            model.Hop * Math.Max(1L, model.Width / 6);
        // The two residual convolutions can each materialize a column buffer. Include the
        // retained input, activations, sums and temporary residuals at the largest upsample.
        long planes = 8L + 2L * model.Vocoder.KernelWidth;
        return checked(planes * elements * sizeof(float));
    }

    public static int FrameTile(PipelineNetwork model, int maximum, long available)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        if (model.Family != PipelineFamily.Vits) return maximum;
        return (int)Math.Clamp(available / FrameBytes(model) - 2L * model.Vocoder.Margin, 1, maximum);
    }

    public static long[] EstimateWorkspace(PipelineLayout layout, int sequence, int speechWindow,
        int speechFrames, long binaryBytes)
    {
        var model = layout.Network;
        if (sequence < 1 || speechWindow < 1 || speechFrames < 1 || binaryBytes < 0)
            throw new ArgumentException("Invalid input workspace.");
        checked
        {
            if (model.Gated != null) return model.Gated.Workspace(sequence, binaryBytes);
            if (model.SequenceClassifier != null) return model.SequenceClassifier.Workspace(model, sequence, binaryBytes);
            if (model.TemporalEmbedding != null) return model.TemporalEmbedding.Workspace(sequence, binaryBytes);
            if (model.CodecEncoder is { } encoder)
                return encoder.Budget((int)Math.Min(int.MaxValue, (long)sequence * encoder.Hop), speechFrames, binaryBytes).Peaks;
            if (model.SpeechEncoder != null) return model.SpeechEncoder.Workspace(model, binaryBytes);
            if (model.Waveform != null) return model.Waveform.Workspace(model, sequence, binaryBytes);
            if (model.Windows != null) return model.Windows.Workspace(1, binaryBytes);
            if (model.Zipformer != null) return model.Zipformer.Workspace(sequence, binaryBytes);
            if (model.RecurrentVideo != null) return model.RecurrentVideo.Workspace(binaryBytes);
            if (model.DepthwiseImage != null) return model.DepthwiseImage.Workspace(binaryBytes);
            if (model.PatchImage != null) return model.PatchImage.Workspace(binaryBytes);
            if (model.PatchDetection != null) return model.PatchDetection.Workspace(binaryBytes);
            if (model.Acoustic != null) return model.Acoustic.Workspace(model, sequence, binaryBytes);
            if (model.Pyramid != null) return model.Pyramid.Workspace(model.Positions, binaryBytes);
            if (model.Family is PipelineFamily.Residual or PipelineFamily.Detection)
                return model.ConvolutionWorkspace(binaryBytes);
            long tokens = model.Family == PipelineFamily.Vits ? 2L * speechWindow + 1 : Math.Min(sequence, model.Positions);
            long vectors = tokens * (8L * model.Width + 2L * model.Expansion) * sizeof(float);
            long attention = 2L * tokens * tokens * model.Heads * sizeof(float);
            var workspace = new long[layout.Blocks.Length];
            Array.Fill(workspace, vectors + attention + binaryBytes);
            if (model.WaveformChannelsPerStep > 0)
            {
                // Initial strided convolutions see the original sample rate, before attention downsampling.
                // Input, convolution, normalization and activation can coexist during feature extraction.
                long convolution = 4L * model.WaveformChannelsPerStep * tokens * sizeof(float);
                workspace[0] = Math.Max(workspace[0], convolution + binaryBytes);
            }
            if (model.Family == PipelineFamily.Vits)
            {
                if (model.Vocoder.Bands is { } bands)
                {
                    for (int i = 0; i < bands.Length; ++i)
                    {
                        var previous = bands[Math.Max(0, i - 1)];
                        long scratch = bands[i].Workspace(previous, speechFrames, i <= model.Flows ? model.Width : 0);
                        workspace[model.Layers + 1 + i] = scratch + (i == 0 ? vectors + 2L * FeatureMatrixFile.ChunkBytes : 0);
                    }
                    return workspace;
                }
                long flow = speechFrames * (long)model.Width * sizeof(float);
                for (int i = model.Layers + 1; i < workspace.Length; i++) workspace[i] = 12 * flow + vectors;
                long tile = speechFrames + 2L * model.Vocoder.Margin;
                workspace[^1] = Math.Max(workspace[^1], tile * FrameBytes(model));
            }
            return workspace;
        }
    }
}
