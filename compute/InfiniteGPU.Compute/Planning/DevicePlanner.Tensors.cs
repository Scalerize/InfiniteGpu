namespace InfiniteGPU.Compute.Planning;

public sealed partial class DevicePlanner
{
    // These are successive offline leases. A single PC can execute them one at a time even
    // when it cannot hold an entire block. Keep ordinary neighbouring blocks together.
    private TiledPlan? TensorPlan(int maximum, int windows, GenerationBudget generation,
        Func<int, long[]> workspaceFor, Func<int, long?>? transfer, long transferLimit)
    {
        if (layout.Sections == null || maximum < 3 || RequiresTail(generation) || devices.Length == 0 ||
            layout.Network.Denoising != null && transfer == null) return null;
        var capable = Array.FindAll(devices, static d => d.SupportsTensorSections || d.Id == Guid.Empty);
        if (capable.Length == 0) return null;
        var sectionLayout = layout;
        int last = layout.Blocks.Length - 1;
        // A terminal CLS/mean pooling step can read the last reduced activations without
        // parameters. Only the section runtime knows how to materialize this empty archive.
        if (last > 1 && layout.Network.Family == PipelineFamily.Encoder &&
            layout.Network.TextEncoder?.PairScore != true && last == layout.Network.Blocks - 1 &&
            layout.Shared.Transfer == 0 && layout.Tied.Transfer == 0 && layout.Blocks[last] == default &&
            layout.AllowedEnds is { } cuts && Array.BinarySearch(cuts, last) < 0 &&
            (transfer?.Invoke(last - 1) ?? 0) <= transferLimit)
        {
            var blocks = layout.Blocks.ToArray();
            blocks[last] = new(0, 16);
            sectionLayout = layout with { AllowedEnds = [.. cuts[..^1], last, last + 1], Blocks = blocks };
        }
        int tile = generation.PrefillChunkTokens;
        if (Try(tile) is { } preferred) return preferred;
        if (tile == 1 || Try(1) is not { } smallest) return null;
        int low = 2, high = tile - 1;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            if (Try(mid) is { } candidate)
            {
                low = mid + 1;
                smallest = candidate;
            }
            else high = mid - 1;
        }
        return smallest;

        TiledPlan? Try(int size)
        {
            var planner = new DevicePlanner(sectionLayout, runtime, size == tile ? workspace : workspaceFor(size),
                capable, scratchDisk, inputDisk);
            return planner.Sections(maximum, windows, generation with { PrefillChunkTokens = size },
                transfer, transferLimit);
        }
    }

    private TiledPlan? Sections(int maximum, int windows, GenerationBudget generation,
        Func<int, long?>? transfer, long transferLimit)
    {
        var stages = new List<BlockStage>();
        var streamed = new HashSet<int>();
        DevicePlanner? compact = null;
        int length = layout.Blocks.Length;
        bool split = false;
        for (int first = 0; first < length;)
        {
            if (stages.Count >= maximum) return null;
            int next = first + 1;
            if (layout.AllowedEnds is { } allowed)
            {
                int cursor = Array.BinarySearch(allowed, next);
                next = cursor < 0 ? allowed[~cursor] : allowed[cursor];
            }
            var stage = Measure(first, next);
            if (Fits(stage, 1))
            {
                // Preserve both the fan-out on the first boundary and the final join.
                int stop = windows > 1 ? first == 0 ? next : length - layout.SerialTail : length;
                var weight = default(BlockFootprint);
                long scratch = 0;
                for (int b = first; b < stop; ++b)
                {
                    weight += layout.Blocks[b];
                    scratch = Math.Max(scratch, workspace[b]);
                    if (b < next || layout.AllowedEnds is { } cuts && Array.BinarySearch(cuts, b + 1) < 0) continue;
                    var longer = Measure(first, b + 1, weight, scratch);
                    if (!Fits(longer, 1)) break;
                    stage = longer;
                }
                stages.Add(stage);
                first = stage.Range.End;
                continue;
            }
            if (first > 0 && first + 1 == next && next <= length - layout.SerialTail &&
                layout.TensorUnits(first, true) > 0 && layout.TensorUnits(first, false) > 0)
            {
                int before = stages.Count;
                var boundary = first < length - 1 ? transfer?.Invoke(first) : transfer?.Invoke(first - 1);
                if (layout.Network.Denoising != null && boundary is not > 0) return null;
                long payload = SectionPayload(layout.Network, generation, boundary);
                if (payload <= transferLimit && Divide(first, true, payload) && Divide(first, false, payload))
                {
                    split = true;
                    first = next;
                    continue;
                }
                stages.RemoveRange(before, stages.Count - before);
            }
            // A large vocabulary or another unsplittable operation may itself require the
            // existing streaming fallback. It must still fit independently on one provider.
            if (layout.Projections.Length == 0) return null;
            if (compact == null)
            {
                var reduced = ReduceProjections(1, out var scratch);
                compact = new(reduced, runtime, scratch, devices, scratchDisk, inputDisk);
            }
            var smaller = compact.Measure(first, next);
            if (!Fits(smaller, 1)) return null;
            streamed.Add(stages.Count);
            stages.Add(smaller);
            first = next;
        }
        if (!split) return null;
        var placements = Assign(stages.ToArray(), windows);
        foreach (int i in streamed) placements[i] = RestoreProjections(placements[i], 1);
        return new(placements, generation.PrefillChunkTokens);

        bool Divide(int block, bool attention, long payload)
        {
            int units = layout.TensorUnits(block, attention);
            int step = layout.TensorStep(block, attention);
            bool paired = attention && layout.Network.PairedAttention(block);
            if (step <= 0 || units % step != 0 || paired && units / 2 % step != 0) return false;
            int first = 0;
            while (first < units)
            {
                if (stages.Count >= maximum) return false;
                int end = paired && first < units / 2 ? units / 2 : units;
                int lo = 1, hi = (end - first) / step;
                BlockStage best = default;
                while (lo <= hi)
                {
                    int groups = lo + (hi - lo) / 2;
                    int take = groups * step;
                    var part = new TensorSection(attention, first, take, units);
                    var weights = layout.TensorBytes(block, part);
                    long scratch = SectionWorkspace(block, part, generation);
                    var candidate = new BlockStage(new(block, 1) { Section = part },
                        checked(runtime + layout.MetadataBytes + weights.Resident + scratch),
                        checked(layout.MetadataBytes + weights.Transfer));
                    if (!Fits(candidate, 1)) hi = groups - 1;
                    else
                    {
                        best = candidate;
                        if (take == end - first) break;
                        lo = groups + 1;
                    }
                }
                if (best.Range.Section == null || !best.Range.Section.Operator(paired).Ends &&
                    AccumulatorBytes(layout.Network, payload) > transferLimit - payload)
                    return false;
                stages.Add(best);
                first += best.Range.Section.Count;
            }
            return true;
        }
    }

    private long SectionWorkspace(int block, TensorSection section, GenerationBudget budget)
    {
        checked
        {
            var network = layout.Network;
            // The prompt workspace already includes two independent residuals,
            // their accumulators, the reference latent and one active T5 branch.
            // PromptTokens alone cannot bound the optional image activation.
            if (network.Denoising is { TextSections: true }) return workspace[block];
            if (network.Contrastive is { } towers)
                return block > towers.Bridge && budget.Labels <= 0 ? workspace[block]
                    : towers.SectionWorkspace(block, section, budget.PrefillChunkTokens, budget.Labels);
            if (section.Attention && network.PatchVideo is { Attention: PatchVideoAttention.Divided } clip)
                return clip.AttentionWorkspace(section, budget.PrefillChunkTokens);
            long length = Math.Max(1, budget.PromptTokens), rows = Math.Min(length, budget.PrefillChunkTokens);
            long width = network.Width, vectors = length * width;
            long extra = network.Waveform?.Weighted == true ? 2 * vectors :
                network.SpeechEncoder?.Weighted == true ? vectors : 0;
            if (network.SequenceClassifier != null) extra += vectors;
            var grid = network.AxialImage ?? network.Depth?.Backbone;
            if (grid != null)
            {
                // Include the block input when it is itself a requested pyramid level.
                extra += grid.Levels.Count(i => i < block) * vectors;
                if (section.Attention && grid.Rotary) extra += length * (grid.Channels / grid.Heads);
            }
            if (!section.Attention)
                return (4 * vectors + rows * (5 * width + (grid?.Gated == true ? 11L : 6L) * section.Count) +
                    extra) * sizeof(float);
            long heads = section.Count, perHead = layout.TensorHeadWidth(block), cells = rows * length;
            long bias = network.TextEncoder?.Bias is TextPositionBias.RelativeKey or TextPositionBias.RelativeKeyQuery
                ? network.TextEncoder.RelativeWorkspace(heads, perHead, length, rows)
                : network.TextEncoder?.Bias == TextPositionBias.Buckets || network.SequenceTables?.Relative == true
                    ? (4 * length + cells) * heads + 8 * length : 0;
            // Relative image attention can gather both a shared and a local table,
            // plus one Int64 grid of offsets. WavLM builds gates for the local heads.
            if (network.PatchImage?.RelativeBias == true) bias = cells * (4 * heads + 2);
            if (network.Waveform is { Buckets: > 0 }) bias = (24 * length + cells) * heads + 8 * length;
            if (network.SequenceClassifier is { } classifier && !section.Second(network.PairedAttention(block)))
            {
                if (classifier.RelativeWidth > 0) bias = (4 * length + cells) * heads + 8 * length;
                if (network.PairedAttention(block)) bias += 2 * cells;
            }
            return (6 * vectors + 5 * length * heads * perHead + 2 * cells * heads + bias + extra) * sizeof(float);
        }
    }

    private static long SectionPayload(PipelineNetwork network, GenerationBudget budget, long? payload)
    {
        // The last prompt layer normally emits one padded tensor. Until the
        // FFN finishes, the branches have separate lengths and rank-3 headers.
        if (network.Denoising is { TextSections: true } && payload is > 0)
            return DiffusionWorkspace.PromptPairBytes(payload.Value);
        if (payload is > 0) return payload.Value;
        if (network.SequenceClassifier != null)
            return checked((4096L + 2L * network.Width * budget.PromptTokens * sizeof(float)) *
                Math.Max(1, budget.Labels));
        return checked(4096L + (long)network.Width * budget.PromptTokens * sizeof(float));
    }

    // The accumulator has exactly one hidden state. A paired activation already
    // includes two equally sized states, plus frame headers.
    private static long AccumulatorBytes(PipelineNetwork network, long bytes) =>
        network.SequenceClassifier != null ? bytes / 2 : bytes;

    private static long SectionTransfer(PipelineNetwork network, GenerationBudget budget, long? payload)
    {
        long bytes = SectionPayload(network, budget, payload);
        return checked(bytes + AccumulatorBytes(network, bytes));
    }

    private bool PreferSections(TiledPlan current, TiledPlan proposed, int tokens, Func<int, long?>? transfer)
    {
        if (transfer == null) return false;
        var regular = Estimate(current, tokens, transfer);
        var split = Estimate(proposed, tokens, transfer);
        return regular is { } a && split is { } b && b.Seconds < a.Seconds;
    }
}
