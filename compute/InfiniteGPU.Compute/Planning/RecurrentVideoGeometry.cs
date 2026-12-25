using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public RecurrentVideoGeometry? RecurrentVideo { get; init; }
}

public enum FrameSampling { Uniform, First }
public enum TemporalPooling { Mean, Last, Max, Hidden }
public enum ClassifierActivation { Identity, Relu, LeakyRelu, Tanh, Gelu }

/// <summary>One residual path. The channel ratio of a grouped kernel determines its group count.</summary>
public sealed record VideoResidual(string Prefix, int InputWidth, int HiddenWidth, int OutputWidth, int Groups,
    int InputSide, int Stride, bool Bottleneck)
{
    [JsonIgnore] public int Side => checked((InputSide + Stride - 1) / Stride);
}

public sealed record VideoRecurrence(int InputWidth, int HiddenWidth, int ProjectionWidth, bool Bidirectional)
{
    [JsonIgnore] public int OutputWidth => checked(ProjectionWidth * (Bidirectional ? 2 : 1));
}

/// <summary>Partition frame convolutions independently, then reassemble the ordered sequence
/// before the first recurrent layer. Subsequent recurrent layers exchange whole sequences.</summary>
public sealed record RecurrentVideoGeometry(int ImageSize, int NumFrames, FrameSampling Sampling,
    TemporalPooling Pooling, ClassifierActivation Activation, float NegativeSlope,
    string Stem, string StemNorm, int StemWidth, int KernelSize, VideoResidual[] Backbone,
    string Lstm, VideoRecurrence[] Recurrent, string? Classifier, int Classes)
{
    public const string Implementation = "resnet_lstm";
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    [JsonIgnore] public int StemSide => checked((ImageSize + 3) / 4);
    [JsonIgnore] public int FirstRecurrent => checked(1 + Backbone.Length);
    [JsonIgnore] public int Blocks => checked(FirstRecurrent + Recurrent.Length);

    internal static PipelineNetwork Read(JsonElement root)
    {
        var shape = root.GetProperty("recurrent_video").Deserialize<RecurrentVideoGeometry>(Options)
            ?? throw new InvalidDataException("Missing recurrent video geometry.");
        shape.Validate();
        return new(PipelineFamily.Residual, shape.Blocks - 2, shape.StemWidth, shape.Backbone.Max(b => b.OutputWidth),
            1, checked(shape.ImageSize * shape.ImageSize), VisualLayers: shape.Backbone.Length) { RecurrentVideo = shape };
    }

    public void Validate()
    {
        if (NumFrames < 1 || ImageSize < 1 || StemWidth < 1 || KernelSize <= 0 || KernelSize % 2 == 0 ||
            Backbone is not { Length: > 0 } || Recurrent is not { Length: > 0 } ||
            !Enum.IsDefined(Sampling) || !Enum.IsDefined(Pooling) || !Enum.IsDefined(Activation) ||
            !float.IsFinite(NegativeSlope) || NegativeSlope < 0 || Classes < 0 || (Classifier == null) != (Classes == 0))
            throw Invalid();
        int width = StemWidth, side = StemSide;
        foreach (var b in Backbone)
        {
            if (b.InputSide != side || b.InputWidth != width || b.Stride is not (1 or 2) ||
                b.HiddenWidth < 1 || b.OutputWidth < 1 || b.Groups < 1 || b.HiddenWidth % b.Groups != 0 ||
                !b.Bottleneck && (b.Groups != 1 || b.HiddenWidth != b.OutputWidth))
                throw Invalid();
            side = b.Side;
            width = b.OutputWidth;
        }
        foreach (var layer in Recurrent)
        {
            if (layer.InputWidth != width || layer.HiddenWidth < 1 || layer.ProjectionWidth < 1 ||
                layer.ProjectionWidth > layer.HiddenWidth) throw Invalid();
            width = layer.OutputWidth;
        }
        static InvalidDataException Invalid() => new("Invalid recurrent video geometry.");
    }

    public int BlockOf(string name)
    {
        if (name.EndsWith(".num_batches_tracked", StringComparison.Ordinal)) return PipelineNetwork.Unused;
        if (name.StartsWith(Stem + ".", StringComparison.Ordinal) || name.StartsWith(StemNorm + ".", StringComparison.Ordinal))
            return 0;
        for (int i = 0; i < Backbone.Length; ++i)
            if (name.StartsWith(Backbone[i].Prefix, StringComparison.Ordinal)) return 1 + i;
        if (Classifier is not null && name.StartsWith(Classifier + ".", StringComparison.Ordinal)) return Blocks - 1;
        if (!name.StartsWith(Lstm, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var suffix = name.AsSpan(Lstm.Length);
        int start = suffix.LastIndexOf("_l", StringComparison.Ordinal);
        if (start < 0) return PipelineNetwork.Unused;
        var index = suffix[(start + 2)..];
        if (index.EndsWith("_reverse", StringComparison.Ordinal)) index = index[..^8];
        return int.TryParse(index, out int layer) && (uint)layer < (uint)Recurrent.Length
            ? FirstRecurrent + layer : PipelineNetwork.Unused;
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == Blocks - 1) return 0;
        checked
        {
            // IGPA header, frame count, a rank-2 or rank-4 tensor and a two-int timeline where needed.
            if (block >= FirstRecurrent)
                return 9 + 20 + sizeof(float) * (long)NumFrames * Recurrent[block - FirstRecurrent].OutputWidth;
            if (block == FirstRecurrent - 1)
                return 9 + NumFrames * (40L + sizeof(float) * (long)Backbone[^1].OutputWidth);
            int side = block == 0 ? StemSide : Backbone[block - 1].Side;
            int width = block == 0 ? StemWidth : Backbone[block - 1].OutputWidth;
            return 9 + NumFrames * (48L + sizeof(float) * (long)side * side * width);
        }
    }

    public long[] Workspace(long binaryBytes, int maxImagePixels = 0)
    {
        if (binaryBytes < 0 || maxImagePixels < 0) throw new ArgumentOutOfRangeException();
        checked
        {
            var bytes = new long[Blocks];
            long input = (long)ImageSize * ImageSize;
            long source = Math.Max(input, maxImagePixels);
            long stem = (long)((ImageSize + 1) / 2) * ((ImageSize + 1) / 2);
            long sequence = (long)NumFrames * Backbone[^1].OutputWidth;
            // Decoded BGR and RGBA views coexist with one processed frame, never with a whole decoded video.
            bytes[0] = binaryBytes + 7 * source + sizeof(float) * (12 * input +
                stem * (3L * KernelSize * KernelSize + 4L * StemWidth) + sequence);
            for (int i = 0; i < Backbone.Length; ++i)
            {
                var b = Backbone[i];
                long from = (long)b.InputSide * b.InputSide, to = (long)b.Side * b.Side;
                long hidden = (b.Bottleneck ? from : to) * b.HiddenWidth;
                long patches = 9L * to * (b.Bottleneck ? b.HiddenWidth : Math.Max(b.InputWidth, b.HiddenWidth));
                long scratch = 2 * from * b.InputWidth + 4 * hidden + 5 * to * b.OutputWidth;
                bytes[1 + i] = sizeof(float) * (scratch + patches + sequence);
            }
            for (int i = 0; i < Recurrent.Length; ++i)
            {
                var layer = Recurrent[i];
                long features = (long)NumFrames * (2L * layer.InputWidth + layer.OutputWidth + 4L * layer.HiddenWidth);
                bytes[FirstRecurrent + i] = sizeof(float) * (features + 24L * layer.HiddenWidth + 3L * Classes);
            }
            return bytes;
        }
    }
}
