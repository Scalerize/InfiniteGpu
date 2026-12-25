using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public MobileImageGeometry? Mobile { get; init; }
}

public enum MobileActivation : byte { Silu, Relu, Relu6, HardSwish }
public enum MobileProjection : byte { Direct, Separable, Inverted, Fused }
public enum ImagePadding : byte { Centered, Same, EndBiased }

/// <summary>One input and one output grid per schedulable residual branch. The
/// optional squeeze gate shares the expanded features with the final projection.</summary>
public sealed record MobileUnit(string Prefix, MobileProjection Projection, MobileActivation Activation,
    int Stride, int Kernel, int Expanded, int Squeeze, int Channels, bool Residual)
{
    public ImagePadding Padding { get; init; }
    public int Dilation { get; init; } = 1;
}

public sealed partial record MobileImageGeometry(int Height, int Width, int StemKernel, int StemChannels,
    MobileActivation Activation, ImagePadding Padding, double Epsilon, bool HardGate, MobileUnit[] Units,
    int Features, bool PoolFirst, int Classes)
{
    public const string Implementation = "mobile_conv";
    public ContextMaskGeometry? Mask { get; init; }
    internal bool OmitHead { get; init; }
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    [JsonIgnore] public int Blocks => checked(Units.Length + (OmitHead ? 1 : 2));

    internal static PipelineNetwork Read(JsonElement root)
    {
        var shape = root.GetProperty("mobile_image").Deserialize<MobileImageGeometry>(Options)
            ?? throw new InvalidDataException("Missing mobile convolution layout.");
        shape.Validate();
        int width = Math.Max(shape.Features, shape.Units.Max(unit => unit.Expanded));
        return new(PipelineFamily.Residual, shape.Units.Length, shape.StemChannels, width, 1,
            checked(shape.Height * shape.Width), VisualLayers: shape.Units.Length) { Mobile = shape };
    }

    public void Validate()
    {
        Mask?.Validate();
        if (Mask != null && (Classes != 0 || PoolFirst)) throw Invalid();
        if (Height < 1 || Width < 1 || StemChannels < 1 || StemKernel <= 0 || StemKernel % 2 == 0 ||
            !Enum.IsDefined(Activation) || !Enum.IsDefined(Padding) || !double.IsFinite(Epsilon) || Epsilon <= 0 ||
            Features <= 0 || Classes < 0 || Units is not { Length: > 0 }) throw Invalid();
        int previous = StemChannels;
        foreach (var unit in Units)
        {
            if (unit == null || string.IsNullOrEmpty(unit.Prefix) || !Enum.IsDefined(unit.Activation) ||
                !Enum.IsDefined(unit.Projection) || !Enum.IsDefined(unit.Padding) || unit.Stride is not (1 or 2) ||
                unit.Dilation < 1 || unit.Dilation > 1 && unit.Stride != 1 ||
                unit.Kernel < 1 || unit.Kernel % 2 == 0 || unit.Expanded <= 0 || unit.Channels < 1 || unit.Squeeze < 0 ||
                unit.Residual && (unit.Stride != 1 || unit.Channels != previous) ||
                unit.Projection == MobileProjection.Direct && (unit.Expanded != unit.Channels || unit.Squeeze > 0) ||
                unit.Projection == MobileProjection.Separable && unit.Expanded != previous)
                throw Invalid();
            previous = unit.Channels;
        }
        static InvalidDataException Invalid() => new("Invalid mobile convolution layout.");
    }

    public int BlockOf(string name)
    {
        if (name.StartsWith("mobile.stem.", StringComparison.Ordinal)) return 0;
        if (name.StartsWith(Mask == null ? "mobile.head." : "mobile.mask.", StringComparison.Ordinal))
            return OmitHead || Classes == 0 && name.StartsWith("mobile.head.classifier.", StringComparison.Ordinal)
                ? PipelineNetwork.Unused : Blocks - 1;
        for (int i = 0; i < Units.Length; i++)
            if (name.StartsWith(Units[i].Prefix, StringComparison.Ordinal)) return i + 1;
        return PipelineNetwork.Unused;
    }

    public ImageFeatureShape After(int block)
    {
        if ((uint)block > (uint)Units.Length) throw new ArgumentOutOfRangeException(nameof(block));
        var state = Reduce(new(Height, Width, 3), 2, StemChannels, Padding);
        for (int i = 0; i < block; i++) state = Reduce(state, Units[i].Stride, Units[i].Channels, Units[i].Padding);
        return state;
    }

    private static ImageFeatureShape Reduce(ImageFeatureShape input, int stride, int channels, ImagePadding padding)
    {
        int Size(int n) => stride == 2 && padding == ImagePadding.EndBiased ? n / 2 : (n - 1) / stride + 1;
        int h = Size(input.Height), w = Size(input.Width);
        if (h < 1 || w < 1) throw new InvalidDataException("A mobile projection produced an empty grid.");
        return new(h, w, channels);
    }
}
