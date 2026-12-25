using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class PositionTableChecks
{
    private static DecoderConfig Configuration(bool cross, int capacity)
    {
        const string shared = "model.shared.weight";
        var config = new DecoderConfig
        {
            ModelType = cross ? CrossAttentionGeometry.Implementation : "gpt2", NumHiddenLayers = 2,
            HiddenSize = 64, VocabSize = 32, NumAttentionHeads = 4, IntermediateSize = 256,
            MaxPositionEmbeddings = capacity, TieWordEmbeddings = true, AttentionBias = true, MlpBias = true,
            Absolute = cross ? null : new("stack.", "gelu_new"),
            CrossAttention = cross ? new("model.decoder.", shared, shared, 32, 2, 1, false, false, true, true,
                new string((char)8191, 2), true, 2) { VariableRows = true } : null,
            Generation = cross ? new() { DecoderStartTokenId = 0 } : null
        };
        var tensors = WeightLayout.ForStage(config.Shape, new(0, 2), false).Select(t =>
            new WeightSlice(t.Name, "params", 0, t.Elements * 2, "F16", t.Dimensions)).ToArray();
        return config.BindWeights(tensors);
    }

    private static void VerifyPhases(bool cross)
    {
        const int small = 256;
        var shortConfig = Configuration(cross, small);
        var config = Configuration(cross, Rows);
        var shape = config.Shape;
        string positions = config.Absolute?.Positions ?? config.CrossAttention!.Root + "embed_positions.weight";
        long growth = (long)(Rows - small) * shape.Width;
        var dense = new Workload(16, 8, InferenceOnly: true, SourceWeightBytes: config.SourceWeightBytes,
            ReturnToEmbedding: true);
        var streamed = dense with { StreamWeights = true };
        var phased = streamed with { PhaseWeights = true, SliceWeightRows = true };
        Require(shape.ResidentPositions(true) == (cross ? 2 * shape.Width : 0), "Miscounted input normalization.");
        foreach (var range in new[] { new LayerRange(0, 1), new(1, 1), new(0, 2) })
        {
            var stage = new StageDefinition(config, phased, range);
            long Difference(Workload job) => PipelinePlanner.EstimateBytes(shape, job, range) -
                PipelinePlanner.EstimateBytes(shortConfig.Shape, job, range);
            long delta = range.Start == 0 ? growth : 0;
            Require(Difference(dense) == delta * dense.WeightBytes && Difference(streamed) == 0 &&
                Difference(phased) == 0, "Resident and tiled position budgets disagree.");
            var tensors = WeightLayout.ForStage(shape, range, dense.ReturnToEmbedding).ToArray();
            long disk = tensors.Sum(t => t.StorageBytes(config.SourceWeightBytes));
            Require(PipelinePlanner.DiskBytes(shape, streamed, range) == disk &&
                disk - PipelinePlanner.DiskBytes(shortConfig.Shape, streamed, range) == delta * config.SourceWeightBytes,
                "Tiling changed the stage download.");
            var cost = WeightPhasePlan.Measure(shape, phased, range);
            var plan = new WeightPhasePlan(stage, cost.MinimumBytes);
            var schedule = plan.RowsFor(positions);
            Require((schedule != null) == (range.Start == 0), "Position phases assigned to the wrong stage.");
            if (schedule != null)
            {
                Require(schedule.SourceRows == Rows + (cross ? 2 : 0) && schedule.Rows == phased.ContextTokens + (cross ? 2 : 0) &&
                    schedule.Stride == config.SourceWeightBytes * shape.Width &&
                    schedule.StartRow(schedule.End - 1) + schedule.HeightAt(schedule.End - 1) == schedule.Rows &&
                    schedule.Part(schedule.Rows - 1) == schedule.End - 1, "The learned table lost its final row.");
                Require(!plan.Permanent.Any(t => t.Name == positions), "Frozen table retained in the permanent archive.");
                if (cross)
                    Require(plan.Part("final_logits_bias") == WeightPhasePlan.Fixed &&
                        plan.Part("model.decoder.layernorm_embedding.weight") == WeightPhasePlan.Fixed,
                        "An affine vector or logit bias was treated as a position table.");
            }
            long actual = plan.FixedBytes + plan.Groups.Sum(group =>
                group.Sum(t => t.StorageBytes(config.SourceWeightBytes))) + plan.Intervals.Sum(slice => slice.Rows * slice.Stride);
            var transfer = WeightPhasePlan.Reload(shape, phased, range, cost.MinimumBytes);
            long omitted = range.Start != 0 ? 0 : (Rows - phased.ContextTokens) * (long)shape.Width * config.SourceWeightBytes;
            Require(actual + omitted == disk && transfer.OmittedBytes == omitted && transfer.Bytes + plan.FixedBytes == actual &&
                transfer.FragmentBytes == plan.Intervals.Sum(t => t.Rows * t.Stride) &&
                transfer.MinimumRequests >= plan.Intervals.Sum(t => t.Count) &&
                plan.FixedBytes + plan.LargestBytes <= cost.MinimumBytes,
                "The charged bytes differ from the physical phases.");
            var longer = phased with { ContextTokens = phased.ContextTokens + 1 };
            var larger = WeightPhasePlan.Reload(shape, longer, range, cost.MinimumBytes);
            Require(larger.Bytes - transfer.Bytes == (schedule?.Stride ?? 0),
                "A reused cost index leaked the context of another assignment.");
            Require(WeightPhasePlan.Reload(shape, phased, range, disk).OmittedBytes == 0,
                "An integral file was incorrectly charged as a prefix.");
        }
    }
}
