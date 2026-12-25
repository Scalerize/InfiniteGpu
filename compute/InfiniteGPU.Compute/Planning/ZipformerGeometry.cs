using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public ZipformerGeometry? Zipformer { get; init; }
}

/// <summary>A group of layers at the same time resolution. Only the group edges change the sampling rate.</summary>
public sealed record ZipformerStack(int Index, int First, int Layers, int Width, int Reduction, int Heads,
    int Query, int Value, int Position, int Kernel, int Expansion, int Basis, bool Nested)
{
    [JsonIgnore] public int Last => checked(First + Layers - 1);
    [JsonIgnore] public string Prefix => $"encoder.encoders.{Index}.";
    [JsonIgnore] public string LayerPrefix => Prefix + (Nested ? "encoder.layers." : "layers.");

    // Keep the relative-position product tiled while retaining the probabilities reused by multiple projections.
    public long AttentionRows(long frames) => Math.Clamp((8L << 20) / sizeof(float) / Heads / frames, 1, frames);
}

public sealed record ZipformerGeometry(ZipformerStack[] Stacks, bool Projected, int OutputReduction,
    int FirstChannels, int MiddleChannels, int Channels, int ExpandedChannels, int Vocabulary, int DecoderWidth,
    int Context, int Blank, string[] Languages, int SharedTokens, int TokensPerLanguage, bool FirstBlockAll, int MaxSymbolsPerStep)
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        IgnoreReadOnlyProperties = true
    };

    // The feature front end uses a 25 ms analysis window, a 10 ms hop and one stride-two convolution.
    public const int SampleRate = 16000, Filters = 80, FrameShift = 160, Fourier = 512, FrameSize = 400;
    // Three 3-frame kernels with strides 1, 2, 1 use nine mel frames. Kaldi rounds to a half-shift.
    public const int MinimumFrames = 9, Receptive = MinimumFrames * FrameShift - FrameShift / 2;
    public const int Frequencies = ((Filters - 1) / 2 - 1) / 2;
    public int Hop => checked(2 * FrameShift * OutputReduction);
    public int Width => Projected ? checked(Stacks[0].Width * OutputReduction) : Stacks.Max(s => s.Width);
    public int Head => checked(Stacks[^1].Last + 1);
    internal bool ExtractFeatures { get; init; }
    internal bool Decoder => Vocabulary > 0 && !ExtractFeatures;
    public int Alignment => Projected ? Math.Max(OutputReduction, Stacks.Max(s => s.Reduction)) : 1;

    /// <summary>Between stacks only the main bank travels. Within a reduced stack retain the live
    /// branch and, for an orthogonal projection, its accumulated residual as well.</summary>
    public (int Width, ZipformerStack? Active, int Additional) StateAfter(int block)
    {
        int width = Stacks[0].Width;
        foreach (var group in Stacks)
        {
            if (block < group.First) break;
            if (block < group.Last)
            {
                if (!Projected && !group.Nested && group.Width >= width) return (group.Width, group, 0);
                return (width, group, Projected ? 2 : 1);
            }
            if (!Projected) width = Math.Max(width, group.Width);
        }
        return (width, null, 0);
    }

    internal static PipelineNetwork Read(JsonElement root)
    {
        var shape = root.GetProperty("zipformer").Deserialize<ZipformerGeometry>(Options)
            ?? throw new InvalidDataException("Missing acoustic geometry.");
        return new(PipelineFamily.Conformer, shape.Head - 1, shape.Width, shape.Stacks.Max(s => s.Expansion),
            shape.Stacks.Max(s => s.Heads), int.MaxValue, Hop: shape.Hop, SampleRate: SampleRate) { Zipformer = shape };
    }

    private ZipformerStack? Group(string name)
    {
        const string prefix = "encoder.encoders.";
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var suffix = name.AsSpan(prefix.Length);
        int dot = suffix.IndexOf('.');
        if (dot <= 0 || !int.TryParse(suffix[..dot], out int index) || (uint)index >= Stacks.Length)
            throw new InvalidDataException("Invalid encoder group.");
        return Stacks[index];
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith("encoder_embed.", StringComparison.Ordinal) || name == "lang_embed.weight") return 0;
        if (name.StartsWith("decoder.", StringComparison.Ordinal) || name.StartsWith("joiner.", StringComparison.Ordinal) ||
            name == "lang_dec.weight") return Decoder ? Head : PipelineNetwork.Unused;
        if (name is "encoder.downsample_output.bias" or "encoder.out_norm.scale" or "encoder.out_norm.eps")
            return Head;
        var group = Group(name);
        if (group == null) return PipelineNetwork.Unused;
        string layers = group.LayerPrefix;
        if (!name.StartsWith(layers, StringComparison.Ordinal))
            return name[group.Prefix.Length..] switch
            {
                "downsample.bias" or "input_scale" => group.First,
                "out_combiner.bypass_scale" => group.Last,
                "proj.weight" or "residual_scales" when Projected && group.Layers > 1 => PipelineNetwork.Shared,
                "proj.weight" or "residual_scales" when Projected => group.First,
                _ => PipelineNetwork.Unused
            };
        var layer = name.AsSpan(layers.Length);
        int dot = layer.IndexOf('.');
        if (dot <= 0 || !int.TryParse(layer[..dot], out int i) || (uint)i >= group.Layers)
            throw new InvalidDataException("Invalid acoustic layer.");
        // Training-only direct scales are distinct from bypass.bypass_scale and bypass_mid.bypass_scale.
        return layer[(dot + 1)..].SequenceEqual("bypass_scale") ? PipelineNetwork.Unused : group.First + i;
    }

    internal bool UsesShared(string name, LayerRange layers)
    {
        var group = Group(name) ?? throw new InvalidDataException("Invalid shared projection.");
        if (layers.End <= group.First || layers.Start > group.Last) return false;
        // Project into the reduced representation at the entrance and back with its transpose at the exit.
        return name.EndsWith(".residual_scales", StringComparison.Ordinal) ||
            layers.Start <= group.First || layers.End > group.Last;
    }

    public int FeatureRows(long frames) =>
        checked((int)Math.Min(frames, Math.Max(1L, (8L << 20) / sizeof(float) / Frequencies / ExpandedChannels)));

    internal long[] Workspace(int positions, long audioBytes)
    {
        checked
        {
            long full = (long)positions * OutputReduction + Alignment - 1;
            long time = 2 * full + 7, bank = full * Width;
            var bytes = new long[Head + 1];
            long filters = time * (4 * Fourier + 3 * Filters);
            long start = time * Filters * FirstChannels;
            long middle = (full + 2) * ((Filters - 1) / 2) * MiddleChannels;
            long stem = full * Frequencies * Channels;
            long tile = (long)FeatureRows(full) * Frequencies;
            long input = Math.Max(4 * start + 3 * middle, 3 * middle + 4 * stem);
            long next = 3 * stem + tile * (4L * ExpandedChannels + 3L * Channels) + bank;
            bytes[0] = audioBytes + sizeof(float) * Math.Max(filters + start, Math.Max(input, next));
            foreach (var group in Stacks)
            {
                long n = (full + group.Reduction - 1) / group.Reduction;
                long vectors = n * (16L * group.Width + 3L * group.Expansion + 2L * group.Basis);
                long rows = group.AttentionRows(n);
                long scores = group.Heads * n * (4 * rows + (Projected || rows == n ? 0 : n));
                long scratch = sizeof(float) * (3 * bank + vectors + scores);
                Array.Fill(bytes, scratch, group.First, group.Layers);
            }
            long decoding = Decoder ? ((long)positions + 24 + Context) * DecoderWidth + 3L * Vocabulary : 0;
            bytes[^1] = sizeof(float) * (4 * bank + decoding);
            return bytes;
        }
    }
}
