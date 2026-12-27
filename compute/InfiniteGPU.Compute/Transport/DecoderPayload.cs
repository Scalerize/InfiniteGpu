using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Transport;

/// <summary>Wire shapes at a decoder cut. The embedding stage may return addresses for all
/// later layers in one packet. Each subsequent request carries only its destination's addresses.</summary>
public static class DecoderPayload
{
    // Reserve room for the operation header and a packed training frame's segment lengths.
    public const int FrameOverhead = 2048;

    public static long ExpertRouteBytes(TransformerShape model) => 2L * (model.Experts?.Selected ?? 0) * sizeof(int);

    public static int MaximumColumns(TransformerShape model) => Math.Max(model.StateWidth, model.StateSpace?.Projected ?? 0);

    public static int TensorWidth(TransformerShape model) => Math.Max(model.Width, model.StateSpace?.Projected ?? 0);

    public static int InputWidth(DecoderConfig config, DecoderOp op) => op is DecoderOp.TensorStateStep or
        DecoderOp.TensorTrainStateStep or DecoderOp.TensorBackwardStateParameters
        ? config.StateSpace?.Projected ?? throw new InvalidDataException("A state update requires a selective decoder.")
        : op >= DecoderOp.TensorInput ? config.HiddenSize : config.StateWidth;

    public static long SelectionBytes(TransformerShape model, int context) =>
        (model.Latent?.Index ?? model.Delta?.Index) is { } index && index.RequiresSelection(context)
            ? (long)index.SelectedGroups * sizeof(int) : 0;

    public static long MaximumRowBytes(TransformerShape model, bool media, int tensorContext = 0) =>
        checked((long)MaximumColumns(model) * sizeof(float) + Math.Max(ExpertRouteBytes(model),
            Math.Max(model.LookupBytes, SelectionBytes(model, tensorContext)) +
            (media && model.Axes != null ? 3L * sizeof(int) : 0)));

    public static long TensorRowBytes(TransformerShape model, bool media, int context) =>
        checked((long)TensorWidth(model) * sizeof(float) + Math.Max(ExpertRouteBytes(model),
            SelectionBytes(model, context) + (media && model.Axes != null ? 3L * sizeof(int) : 0)));

    /// <summary>A single decision on the leader keeps top-k choices identical across devices.
    /// The two integer lanes contain ids, then raw FP32 bits, never BF16-rounded scores.</summary>
    public static void ValidateRoutes(ExpertGeometry experts, int count, int[]? routes)
    {
        int k = experts.Selected;
        if (count < 1 || k < 1 || routes == null || routes.Length != 2L * k * count)
            throw new InvalidDataException("Invalid sparse route dimensions.");
        int slots = routes.Length / 2;
        // Most routers select few experts. Keep the common case allocation-free and cap
        // validation work for a checkpoint selecting a large fraction of its experts.
        var seen = k > 16 ? new HashSet<int>() : null;
        for (int start = 0; start < slots; start += k)
        {
            seen?.Clear();
            for (int i = start; i < start + k; i++)
            {
                int id = routes[i];
                float weight = BitConverter.Int32BitsToSingle(routes[slots + i]);
                if ((uint)id >= experts.Count || !float.IsFinite(weight) || weight < 0 ||
                    (seen == null ? routes.AsSpan(start, i - start).Contains(id) : !seen.Add(id)))
                    throw new InvalidDataException("Invalid sparse routing decision.");
            }
        }
    }

    public static int AddressesPerRow(PerLayerEmbedding? embedding, LayerRange layers)
    {
        return embedding == null ? 0 : checked(embedding.CountIn(layers) * embedding.Heads);
    }

    /// <summary>Check an inbound follower request before forwarding it to the isolated process.
    /// Only forward passes count toward the assigned token budget.</summary>
    public static int ValidateFollower(StageDefinition stage, DecoderRequest request)
    {
        bool tensor = stage.Layers.Slice is { Index: > 0 };
        if (tensor && stage.Workload.Training) return ValidateTensorTraining(stage, request);
        if (tensor && request.Op is not (DecoderOp.TensorAttention or DecoderOp.TensorFeedForward or DecoderOp.Source or
                DecoderOp.TensorCrossAttention or DecoderOp.TensorProject or DecoderOp.Release or
                DecoderOp.TensorStateParameters or DecoderOp.TensorStateStep) ||
            !tensor && request.Op >= DecoderOp.TensorInput)
            throw new InvalidDataException("Unexpected operation for the assigned decoder.");
        if (tensor)
        {
            request.ValidatePacking();
            if (request.Session == Guid.Empty || request.Position < 0 ||
                (stage.Workload.AdapterRank > 0 ? request.Version <= 0 : request.Version != 0) ||
                request.Checkpoint != null || request.StepSize != 0 || request.SkipProjection ||
                request.Op == DecoderOp.Release && request.Activations != null ||
                request.Op is DecoderOp.TensorAttention or DecoderOp.TensorCrossAttention or DecoderOp.Source &&
                    stage.Layers.Slice!.Heads == 0 ||
                request.Op is DecoderOp.TensorCrossAttention or DecoderOp.Source && stage.Config.CrossAttention == null ||
                request.Op is not (DecoderOp.Release or DecoderOp.TensorProject) &&
                    (request.Op is DecoderOp.TensorStateParameters or DecoderOp.TensorStateStep) != (stage.Config.StateSpace != null))
                throw new InvalidDataException("Invalid tensor request.");
            if (request.Op == DecoderOp.Source)
            {
                int columns = stage.Config.HiddenSize;
                if (request.Activations is not { Length: > 0 } source || source.Length % columns != 0 ||
                    source.Length / columns > stage.Workload.ChunkTokens ||
                    request.Position > stage.Config.CrossAttention!.SourceRows - source.Length / columns)
                    throw new InvalidDataException("Unexpected encoder row transfer.");
                return 0;
            }
        }
        if (request.Tokens != null && request.Op != DecoderOp.Loss ||
            request.LookupRows != null && request.Op is not (DecoderOp.Decode or DecoderOp.Forward or
                DecoderOp.TensorFeedForward or DecoderOp.TensorAttention))
            throw new InvalidDataException("Unexpected token payload on a follower.");
        if (request.Op == DecoderOp.TensorProject)
        {
            if (stage.Layers.Slice is not { TokenCount: > 0 } || request.Position < 1 ||
                request.Position > stage.Workload.ContextTokens || request.Activations?.Length != stage.Config.HiddenSize)
                throw new InvalidDataException("Invalid vocabulary projection request.");
            return 1;
        }
        if (request.Op is not (DecoderOp.Decode or DecoderOp.Forward or DecoderOp.Backward or DecoderOp.Revisit or
            DecoderOp.TensorAttention or DecoderOp.TensorCrossAttention or DecoderOp.TensorFeedForward or
            DecoderOp.TensorStateParameters or DecoderOp.TensorStateStep)) return 0;

        var config = stage.Config;
        bool gradient = request.Op == DecoderOp.Backward;
        int width = gradient && stage.Last ? config.HiddenSize : InputWidth(config, request.Op);
        if (request.Activations is not { Length: > 0 } data || data.Length % width != 0 ||
            data.Length / width > stage.Workload.ChunkTokens)
            throw new InvalidDataException("Unexpected decoder activation dimensions.");
        if (request.Op == DecoderOp.Revisit)
        {
            request.ValidatePacking();
            if (config.Latent?.Loop?.Visits(stage.Layers) is not > 1)
                throw new InvalidDataException("Unexpected repeat for this decoder stage.");
            return 0;
        }
        if (gradient) return 0;

        int count = data.Length / width;
        if (tensor && request.Position > stage.Workload.ContextTokens - count)
            throw new InvalidDataException("Tensor request exceeds the reserved context.");
        if (request.Op == DecoderOp.TensorFeedForward && config.Experts is { } experts)
        {
            // Mixed dense/sparse stacks are checked against the exact layer by the stage cursor.
            if (request.LookupRows != null || !experts.Pattern.Contains('d'))
                ValidateRoutes(experts, count, request.LookupRows);
            return count;
        }
        var lexical = tensor ? null : config.Delta?.Streams?.Lexical;
        long addresses = (long)count * AddressesPerRow(lexical, stage.Layers);
        if (request.Op == DecoderOp.TensorAttention && (config.Latent?.Index ?? config.Delta?.Index) is { } index)
        {
            // Only the native cursor knows whether this exact layer needs a selection.
            if (request.LookupRows != null) index.ValidateSelection(request.Position, count, request.LookupRows);
        }
        else if (config.Latent is { Index: { } shared } latent && latent.Shared(stage.Layers.Start))
            shared.ValidateSelection(request.Position, count, request.LookupRows);
        else if (addresses == 0 ? request.LookupRows != null : request.LookupRows?.Length != addresses)
            throw new InvalidDataException("Unexpected layer lookup dimensions.");
        else if (request.LookupRows is { } rows)
        {
            uint size = (uint)(lexical?.Rows ?? stage.Workload.ContextTokens);
            foreach (int row in rows)
                if ((uint)row >= size) throw new InvalidDataException("Invalid layer lookup address.");
        }
        bool grid = request.Op is DecoderOp.Decode or DecoderOp.TensorAttention &&
            config.Axes != null && stage.Workload.LeaderMediaFileBytes > 0;
        if (grid ? request.RotaryPositions?.Length != 3L * count : request.RotaryPositions != null)
            throw new InvalidDataException("Unexpected rotary coordinates.");
        if (request.SequenceLengths is { } lengths && lengths.Sum() != count)
            throw new InvalidDataException("Unexpected packed row count.");
        return count;
    }

    private static int ValidateTensorTraining(StageDefinition stage, DecoderRequest request)
    {
        request.ValidatePacking();
        var slice = stage.Layers.Slice!;
        if (!stage.Workload.TrainingOnly || request.Session == Guid.Empty || request.Position < 0 ||
            request.Version < 0 || request.Tokens != null || request.Checkpoint != null || request.LookupRows != null ||
            request.RotaryPositions != null || request.SkipProjection || request.ExtendedContext ||
            (request.Op == DecoderOp.Commit ? !double.IsFinite(request.StepSize) || request.StepSize is <= 0 or > 1
                : request.StepSize != 0))
            throw new InvalidDataException("Invalid tensor update envelope.");
        switch (request.Op)
        {
            case DecoderOp.Prepare or DecoderOp.Commit or DecoderOp.Abort:
                if (request.Activations != null) throw new InvalidDataException("Unexpected tensor control payload.");
                return 0;
            case DecoderOp.TensorReadGradient or DecoderOp.TensorWriteGradient:
                var tile = TensorTraining.Tile.At(stage.Config.Shape, stage.Workload.AdapterRank, slice, request.Position);
                if (request.Op == DecoderOp.TensorReadGradient ? request.Activations != null :
                    request.Activations?.Length != tile.Elements)
                    throw new InvalidDataException("Unexpected gradient tile payload.");
                return 0;
        }
        var phases = TensorTraining.Phases.For(stage.Config);
        if (!phases.Forward(request.Op) && !phases.Backward(request.Op) ||
            (request.Op == phases.First || request.Op == phases.BackwardFirst) && !phases.IncludesFirst(slice))
            throw new InvalidDataException("Operation outside the tensor training assignment.");
        int width = InputWidth(stage.Config, request.Op);
        if (request.Activations is not { Length: > 0 } data || data.Length % width != 0 ||
            data.Length / width > stage.Workload.ChunkTokens ||
            request.SequenceLengths is { } lengths && lengths.Sum() != data.Length / width)
            throw new InvalidDataException("Unexpected tensor training dimensions.");
        return phases.Forward(request.Op) ? data.Length / width : 0;
    }
}
