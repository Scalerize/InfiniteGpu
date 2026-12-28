namespace InfiniteGPU.Compute.Operators;

/// <summary>Paired features of each attention head with optional indexed cosines and sines.</summary>
public sealed record RotaryEmbedding : PortableOperation
{
    public bool Indexed { get; }
    public bool Interleaved { get; }
    public int Channels { get; }
    public int? Heads { get; }

    public RotaryEmbedding(bool indexed = false, bool interleaved = false, int channels = 0, int? heads = null)
        : base(OperationKind.RotaryEmbedding)
    {
        if (channels < 0 || (channels & 1) != 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (heads is <= 0) throw new ArgumentOutOfRangeException(nameof(heads));
        Indexed = indexed;
        Interleaved = interleaved;
        Channels = channels;
        Heads = heads;
    }

    public override bool Accepts(int inputs) => inputs == (Indexed ? 4 : 3);

    public RotaryLayout Resolve(ReadOnlySpan<long> tokens, ReadOnlySpan<long> cosine, ReadOnlySpan<long> sine,
        ReadOnlySpan<long> positions = default)
    {
        if (tokens.Length is not (3 or 4) || !cosine.SequenceEqual(sine) || tokens.ContainsAnyInRange(long.MinValue, 0))
            throw Invalid();
        bool packed = tokens.Length == 3;
        long heads = packed ? Heads ?? throw Invalid() : tokens[1];
        if (!packed && Heads != null && heads != Heads || packed && tokens[^1] % heads != 0) throw Invalid();
        long width = packed ? tokens[^1] / heads : tokens[^1];
        long rotated = Channels == 0 ? width : Channels;
        if ((width & 1) != 0 || rotated > width) throw Invalid();
        long batches = tokens[0], sequence = tokens[^2];
        if (Indexed)
        {
            if (cosine.Length != 2 || cosine[0] <= 0 || positions.Length != 2 ||
                positions[0] != batches || positions[1] != sequence) throw Invalid();
        }
        else if (!positions.IsEmpty || cosine.Length != 3 || cosine[0] != batches || cosine[1] != sequence)
            throw Invalid();
        if (cosine[^1] != rotated / 2) throw Invalid();
        return new(packed, heads, width, rotated);

        static InvalidDataException Invalid() => new("Invalid rotary embedding heads, cache or position layout.");
    }

    // Both the TorchSharp decoder and the portable expression emitter apply the same rotation.
    public static (T First, T Second) Rotate<T>(T first, T second, T cosine, T sine,
        Func<T, T, T> multiply, Func<T, T, T> subtract, Func<T, T, T> add) =>
        (subtract(multiply(first, cosine), multiply(second, sine)),
         add(multiply(second, cosine), multiply(first, sine)));
}

public readonly record struct RotaryLayout(bool Packed, long Heads, long Width, long Rotated);
