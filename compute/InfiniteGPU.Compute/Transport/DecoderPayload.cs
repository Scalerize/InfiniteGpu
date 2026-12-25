using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Transport;

/// <summary>Wire shapes at a decoder cut. The embedding stage may return addresses for all
/// later layers in one packet. Each subsequent request carries only its destination's addresses.</summary>
public static class DecoderPayload
{
    // Reserve room for the operation header and a packed training frame's segment lengths.
    public const int FrameOverhead = 2048;

    public static long MaximumRowBytes(TransformerShape model, bool media) =>
        checked((long)model.StateWidth * sizeof(float) + model.LookupBytes +
            (media && model.Axes != null ? 3 * sizeof(int) : 0));

    public static int AddressesPerRow(PerLayerEmbedding? embedding, LayerRange layers)
    {
        return embedding == null ? 0 : checked(embedding.CountIn(layers) * embedding.Heads);
    }

    /// <summary>Check an inbound follower request before forwarding it to the isolated process.
    /// Only forward passes count toward the assigned token budget.</summary>
    public static int ValidateFollower(StageDefinition stage, DecoderRequest request)
    {
        if (request.Tokens != null && request.Op != DecoderOp.Loss ||
            request.LookupRows != null && request.Op is not (DecoderOp.Decode or DecoderOp.Forward))
            throw new InvalidDataException("Unexpected token payload on a follower.");
        if (request.Op is not (DecoderOp.Decode or DecoderOp.Forward or DecoderOp.Backward or DecoderOp.Revisit)) return 0;

        var config = stage.Config;
        bool gradient = request.Op == DecoderOp.Backward;
        int width = gradient && stage.Last ? config.HiddenSize : config.StateWidth;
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
        var lexical = config.Delta?.Streams?.Lexical;
        long addresses = (long)count * AddressesPerRow(lexical, stage.Layers);
        if (config.Latent is { Index: { } index } latent && latent.Shared(stage.Layers.Start))
            addresses = checked(Math.Clamp((long)request.Position + count - index.Budget, 0, count) * index.Budget);
        if (addresses == 0 ? request.LookupRows != null : request.LookupRows?.Length != addresses)
            throw new InvalidDataException("Unexpected layer lookup dimensions.");
        if (request.LookupRows is { } rows)
        {
            uint size = (uint)(lexical?.Rows ?? stage.Workload.ContextTokens);
            foreach (int row in rows)
                if ((uint)row >= size) throw new InvalidDataException("Invalid layer lookup address.");
        }
        bool grid = request.Op == DecoderOp.Decode && config.Axes != null && stage.Workload.LeaderMediaFileBytes > 0;
        if (grid ? request.RotaryPositions?.Length != 3L * count : request.RotaryPositions != null)
            throw new InvalidDataException("Unexpected rotary coordinates.");
        if (request.SequenceLengths is { } lengths && lengths.Sum() != count)
            throw new InvalidDataException("Unexpected packed row count.");
        return count;
    }
}
