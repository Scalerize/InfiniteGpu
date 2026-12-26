using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

public enum TextPositionBias { None, Buckets, RelativeKey, RelativeKeyQuery }

/// <summary>Shape constraints shared by the encoder window reader and the admission planner.
/// A row tile only changes transient allocations. Every query still sees the entire sequence.</summary>
public sealed record TextEncoderGeometry(int PositionOffset, bool PairScore, TextPositionBias Bias)
{
    public static bool UsesPaddedPositions(string? architecture) =>
        architecture is "roberta" or "xlm-roberta" or "mpnet" or "camembert" or "xlm-roberta-xl";

    // Relative offsets are signed distances between tokens. They never index
    // an absolute table and therefore need no leading slots for padding IDs.
    public static int FirstPosition(string? architecture, string? kind, int padding) =>
        UsesPaddedPositions(architecture) && kind is not ("relative_key" or "relative_key_query")
            ? checked(padding + 1) : 0;

    internal static TextEncoderGeometry Read(JsonElement config, string? architecture)
    {
        string? kind = config.TryGetProperty("position_embedding_type", out var value) ? value.GetString() : null;
        int padding = config.TryGetProperty("pad_token_id", out var pad) && pad.ValueKind == JsonValueKind.Number &&
            pad.TryGetInt32(out int id) ? id : 0;
        var bias = kind switch
        {
            "relative_key" => TextPositionBias.RelativeKey,
            "relative_key_query" => TextPositionBias.RelativeKeyQuery,
            _ when architecture == "mpnet" => TextPositionBias.Buckets,
            _ => TextPositionBias.None
        };
        bool score = config.TryGetProperty("pair_score", out var pair) && pair.ValueKind == JsonValueKind.True;
        return new(FirstPosition(architecture, kind, padding), score, bias);
    }

    public int Capacity(int positions, int maximum)
    {
        if (PositionOffset < 0 || positions <= PositionOffset || maximum <= 0)
            throw new InvalidDataException("Invalid encoder positions.");
        return Math.Min(positions - PositionOffset, maximum);
    }

    public long[] Workspace(PipelineNetwork model, int sequence, int tile, long binaryBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tile);
        checked
        {
            long length = Capacity(model.Positions, sequence), rows = Math.Min(length, tile);
            long vectors = length * model.Width, cells = rows * length;
            long bias = Bias switch
            {
                TextPositionBias.Buckets => (4 * length + cells) * model.Heads + 8 * length,
                TextPositionBias.RelativeKey or TextPositionBias.RelativeKeyQuery =>
                    RelativeWorkspace(model, length, rows),
                _ => 0
            };
            // Q/K/V and the full context coexist with the score tile. Their storage
            // has been released before the feed-forward projection expands its rows.
            long attention = 10 * vectors + 2 * cells * model.Heads + bias;
            long projection = 4 * vectors + rows * (4L * model.Width + 2L * model.Expansion);
            long bytes = Math.Max(attention, projection) * sizeof(float) + binaryBytes;
            var peaks = new long[model.Blocks];
            Array.Fill(peaks, bytes);
            peaks[0] = 6 * vectors * sizeof(float) + binaryBytes;
            peaks[^1] = 4 * vectors * sizeof(float) + binaryBytes;
            return peaks;
        }
    }

    private long RelativeWorkspace(PipelineNetwork model, long length, long rows) =>
        RelativeWorkspace(model.Heads, model.Width / model.Heads, length, rows);

    internal long RelativeWorkspace(long heads, long width, long length, long rows)
    {
        checked
        {
            long band = length + rows - 1;
            // The window's signed distance table, its reversed query band and the
            // projected diagonals. RelativeScores.AddKeys bounds extra packing and
            // score buffers by one output plane or the smallest single key.
            long distances = ((2 * length - 1) + band) * width;
            long keys = Bias == TextPositionBias.RelativeKeyQuery
                ? rows * Math.Max(heads * length, width + 2 * heads) : 0;
            return distances + rows * heads * band + keys;
        }
    }
}

/// <summary>Window counts include the shorter final segments. A paired classifier sees
/// both inputs in one sequence, whereas independent sentence embeddings use two streams.</summary>
public readonly record struct TextWindows(long Count, long Tokens, int Longest)
{
    public static TextWindows Single(int length, int limit, int specials = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegative(specials);
        if (limit <= specials) throw new InvalidDataException("No room for text in this model.");
        if (length == 0) return default;
        long windows = 1 + (length - 1) / (limit - specials);
        return new(windows, checked(length + windows * specials), Math.Min(length, limit - specials) + specials);
    }

    public static TextWindows Pair(int left, int right, int limit, int specials,
        out int leftStep, out int rightStep)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(specials);
        int room = checked(limit - specials);
        if (room < 2 || left <= 0 || right <= 0)
            throw new InvalidDataException("A text pair needs two nonempty inputs and space for both sequences.");
        leftStep = Math.Min(left, Math.Max(room / 2, room - right));
        rightStep = room - leftStep;
        long a = 1 + (left - 1) / leftStep, b = 1 + (right - 1) / rightStep;
        long windows = checked(a * b);
        return new(windows, checked(left * b + right * a + windows * specials),
            leftStep + Math.Min(right, rightStep) + specials);
    }

    public static TextWindows operator +(TextWindows a, TextWindows b) =>
        new(checked(a.Count + b.Count), checked(a.Tokens + b.Tokens), Math.Max(a.Longest, b.Longest));

    // An IGPA file header precedes the frames. A sequence classifier carries
    // both the encoder and the shifted decoder state with the same dimensions.
    public long TransferBytes(int width, int branches, int states = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(branches);
        if (states is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(states));
        Int128 bytes = (Int128)Tokens * width * sizeof(float) * states + (Int128)Count * (4 + 20 * states)
            + Math.Min(Count, branches) * 9;
        return (long)Int128.Min(bytes, long.MaxValue);
    }
}
