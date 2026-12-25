using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public enum ImageOperation
{
    Convolution, MaxPool, AveragePool, GlobalAveragePool, GlobalMaxPool, Flatten, Linear, BatchNorm,
    LayerNorm, RmsNorm, Activation, Softmax, Add, Multiply, Concatenate
}

public readonly record struct ImageDimensions(int Channels, int Height, int Width)
{
    [JsonIgnore] public bool Vector => Height == 0 && Width == 0;
    [JsonIgnore] public long Elements => checked((long)Channels * (Vector ? 1 : (long)Height * Width));
}

public readonly record struct SpatialPair(int Y, int X)
{
    public long[] Values() => [Y, X];
}

/// <summary>One operation in an explicitly ordered NCHW graph. Source zero is the input,
/// source n is the output of layer n. Unary operations consume the preceding value.</summary>
public sealed record ImageLayer(ImageOperation Operation, string Module, ImageDimensions Output,
    string Activation = "identity", ConvolutionKernel? Kernel = null, int Groups = 1,
    SpatialPair Size = default, SpatialPair Stride = default, SpatialPair Padding = default,
    SpatialPair Dilation = default, int Source = -1, double Epsilon = 1e-5, bool IncludePad = true);

public sealed record ImageLayers(ImageDimensions Input, ImageLayer[] Layers)
{
    public const string Implementation = "image_layers";

    internal static ImageLayers Read(JsonElement root) =>
        root.GetProperty("image_layers").Deserialize<ImageLayers>(HybridModel.Options)
            ?? throw new InvalidDataException(TensorProgram.Missing);

    internal PipelineNetwork Network()
    {
        if (Input.Channels != 3 || Input.Height < 1 || Input.Width < 1 || Layers is not { Length: > 0 })
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = Workspace(0, 0);
        return new(PipelineFamily.Whole, Layers.Length, Layers.Max(l => l.Output.Channels),
            1, 1, checked(Input.Height * Input.Width)) { ImageLayers = this };
    }

    public int[] LastUses()
    {
        var uses = new int[Layers.Length + 1];
        for (int i = 0; i < Layers.Length; i++)
        {
            uses[i] = i;
            int source = Layers[i].Source;
            if (source < -1 || source > i) throw new InvalidDataException("A layer refers to an unavailable output.");
            if (source >= 0) uses[source] = i;
        }
        return uses;
    }

    public long[] Workspace(long binaryBytes, int imagePixels)
    {
        checked
        {
            var uses = LastUses();
            long live = Input.Elements, peak = live * 3;
            for (int i = 0; i < Layers.Length; ++i)
            {
                var layer = Layers[i];
                var before = i == 0 ? Input : Layers[i - 1].Output;
                var after = layer.Output;
                if (after.Channels < 1 || !after.Vector && (after.Height < 1 || after.Width < 1) ||
                    after.Elements > int.MaxValue) throw new InvalidDataException(TensorProgram.Incomplete);
                long scratch = layer.Operation == ImageOperation.Convolution ?
                    (long)after.Height * after.Width * before.Channels * layer.Size.X * layer.Size.Y : 0;
                peak = Math.Max(peak, live + after.Elements * 4 + scratch);
                live += after.Elements;
                if (uses[i] == i) live -= before.Elements;
                if (layer.Source >= 0 && layer.Source < i && uses[layer.Source] == i)
                    live -= layer.Source == 0 ? Input.Elements : Layers[layer.Source - 1].Output.Elements;
            }
            return [binaryBytes + 8L * imagePixels + peak * sizeof(float) +
                FeatureMatrixFile.Workspace(Layers[^1].Output.Elements, Layers[^1].Output.Channels, 4)];
        }
    }
}
