using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    // An explicit ordered description supplies operations without weights (including pools
    // and activations). Never infer their position from the order of safetensors entries.
    private CheckpointBinding? BindLayers()
    {
        if (!_config.TryGetProperty("input_shape", out var input) || input.ValueKind != JsonValueKind.Array ||
            !_config.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array ||
            layers.GetArrayLength() == 0 || layers[0].ValueKind != JsonValueKind.Object ||
            !layers[0].TryGetProperty("type", out _)) return null;
        if (input.GetArrayLength() != 3 || input[0].GetInt32() != 3 ||
            input[1].GetInt32() < 1 || input[2].GetInt32() < 1) throw Invalid();
        var initial = new ImageDimensions(3, input[1].GetInt32(), input[2].GetInt32());
        var sequence = new ImageLayer[layers.GetArrayLength()];
        var state = initial;
        for (int i = 0; i < sequence.Length; i++)
        {
            var layer = BindLayer(layers[i], state, initial, sequence.AsSpan(0, i));
            sequence[i] = layer;
            state = layer.Output;
        }
        var graph = new ImageLayers(initial, sequence);
        string[] tasks = state.Vector && sequence[^1].Operation is ImageOperation.Linear or ImageOperation.Softmax
            ? ["image-classification", "image-feature-extraction"] : ["image-feature-extraction"];
        Resolved["model_type"] = ImageLayers.Implementation;
        Resolved["image_layers"] = JsonSerializer.SerializeToNode(graph, HybridModel.Options);
        return new(new(ImageLayers.Implementation, tasks), graph.Network(), JsonSerializer.SerializeToUtf8Bytes(Resolved));
    }

    private ImageLayer BindLayer(JsonElement layer, ImageDimensions input, ImageDimensions initial,
        ReadOnlySpan<ImageLayer> previous)
    {
        string type = Text("type").Replace("_", "").ToLowerInvariant();
        string name = Text("name");
        string activation = Text("activation", "identity");
        if (name.Any(char.IsControl) || !Supported(activation)) throw Invalid();
        int channels = input.Channels;
        switch (type)
        {
            case "conv2d" or "convolution2d":
            case "maxpool2d" or "maxpooling2d":
            case "avgpool2d" or "averagepooling2d":
                if (input.Vector || Flag("ceil_mode", false)) throw Invalid();
                bool conv = type.StartsWith("conv", StringComparison.Ordinal);
                int groups = Number("groups", 1);
                var size = Pair("kernel_size", Pair("pool_size", default));
                var stride = Pair("stride", Pair("strides", conv ? new(1, 1) : size));
                var dilation = Pair("dilation", new(1, 1));
                var pad = Pair("padding", default);
                var operation = conv ? ImageOperation.Convolution :
                    type.StartsWith("max", StringComparison.Ordinal) ? ImageOperation.MaxPool : ImageOperation.AveragePool;
                if (groups < 1 || channels % groups != 0 || !conv && groups != 1 ||
                    operation == ImageOperation.AveragePool && dilation != new SpatialPair(1, 1)) throw Invalid();
                ConvolutionKernel? kernel = null;
                if (conv)
                {
                    long[] dims = Shape(name + ".weight", 4);
                    channels = Number("out_channels", Number("filters", checked((int)dims[0])));
                    if (channels <= 0 || channels % groups != 0) throw Invalid();
                    if (size == default) size = new(checked((int)dims[2]), checked((int)dims[3]));
                    var layout = ConvolutionKernel.Match(dims, input.Channels / groups, channels, [size.Y, size.X])
                        ?? throw Invalid();
                    kernel = new(name, layout, Bias(channels));
                }
                else if (pad.Y > size.Y / 2 || pad.X > size.X / 2) throw Invalid();
                int height = Extent(input.Height, size.Y, stride.Y, pad.Y, dilation.Y);
                int width = Extent(input.Width, size.X, stride.X, pad.X, dilation.X);
                return new(operation, name, new(channels, height, width), activation, kernel, groups,
                    size, stride, pad, dilation, IncludePad: Flag("count_include_pad", true));
            case "globalavgpool2d" or "globalaveragepooling2d" or "globalmaxpool2d" or "globalmaxpooling2d":
                if (input.Vector) throw Invalid();
                bool max = type.StartsWith("globalmax", StringComparison.Ordinal);
                return new(max ? ImageOperation.GlobalMaxPool : ImageOperation.GlobalAveragePool, name,
                    Flag("keepdims", false) ? new(channels, 1, 1) : new(channels, 0, 0), activation);
            case "flatten":
                return new(ImageOperation.Flatten, name, new(checked((int)input.Elements), 0, 0), activation);
            case "linear" or "dense":
                var matrix = Shape(name + ".weight", 2);
                if (!input.Vector || matrix[1] != channels ||
                    Number("out_features", Number("units", (int)matrix[0])) != matrix[0]) throw Invalid();
                Bias((int)matrix[0]);
                return new(ImageOperation.Linear, name, new((int)matrix[0], 0, 0), activation);
            case "batchnorm2d" or "batchnormalization" or "layernorm" or "layernormalization" or "rmsnorm":
                var norm = type.StartsWith("batch", StringComparison.Ordinal) ? ImageOperation.BatchNorm :
                    type == "rmsnorm" ? ImageOperation.RmsNorm : ImageOperation.LayerNorm;
                if (norm == ImageOperation.BatchNorm)
                {
                    Vector(name + ".running_mean", channels);
                    Vector(name + ".running_var", channels);
                }
                else if (!input.Vector) throw Invalid();
                Vector(name + ".weight", channels);
                if (norm != ImageOperation.RmsNorm) Vector(name + ".bias", channels);
                double epsilon = layer.TryGetProperty("eps", out var eps) ? eps.GetDouble() :
                    layer.TryGetProperty("epsilon", out var alt) ? alt.GetDouble() : 1e-5;
                if (!double.IsFinite(epsilon) || epsilon <= 0) throw Invalid();
                return new(norm, name, input, activation, Epsilon: epsilon);
            case "add" or "multiply" or "concat":
                int source = Number("source", -1);
                if ((uint)source > previous.Length) throw Invalid();
                var other = source == 0 ? initial : previous[source - 1].Output;
                if (other.Height != input.Height || other.Width != input.Width ||
                    type != "concat" && other.Channels != channels) throw Invalid();
                var join = type == "add" ? ImageOperation.Add : type == "multiply" ? ImageOperation.Multiply :
                    ImageOperation.Concatenate;
                if (type == "concat") channels = checked(channels + other.Channels);
                return new(join, name, input with { Channels = channels }, activation, Source: source);
            case "softmax":
                if (Number("axis", 1) != 1 && !(input.Vector && Number("axis", 1) == -1)) throw Invalid();
                return new(ImageOperation.Softmax, name, input);
            case "dropout" or "activation":
                return new(ImageOperation.Activation, name, input, activation);
            default:
                return Supported(type) ? new(ImageOperation.Activation, name, input, type)
                    : throw new NotSupportedException(TensorProgram.Unknown);
        }

        string Text(string key, string fallback = "") =>
            layer.TryGetProperty(key, out var item) ? item.GetString() ?? throw Invalid() : fallback;
        int Number(string key, int fallback) => layer.TryGetProperty(key, out var item) ? item.GetInt32() : fallback;
        bool Flag(string key, bool fallback) => layer.TryGetProperty(key, out var item) ? item.GetBoolean() : fallback;
        SpatialPair Pair(string key, SpatialPair fallback)
        {
            if (!layer.TryGetProperty(key, out var item)) return fallback;
            if (item.ValueKind == JsonValueKind.Number) return new(item.GetInt32(), item.GetInt32());
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2) throw Invalid();
            return new(item[0].GetInt32(), item[1].GetInt32());
        }
        bool Bias(int channels)
        {
            bool has = Has(name + ".bias");
            if (has != Flag("bias", Flag("use_bias", has))) throw Invalid();
            if (has) Vector(name + ".bias", channels);
            return has;
        }
        static int Extent(int length, int kernel, int stride, int pad, int dilation)
        {
            if (kernel < 1 || stride < 1 || pad < 0 || dilation < 1) throw Invalid();
            long available = length + 2L * pad - (long)dilation * (kernel - 1) - 1;
            return available >= 0 ? checked((int)(available / stride + 1)) : throw Invalid();
        }
        static bool Supported(string name) => name is "linear" or "identity" or "relu" or "relu2" or "gelu" or
            "gelu_new" or "gelu_pytorch_tanh" or "gelu_fast" or "quick_gelu" or "silu" or "swish" or
            "sigmoid" or "mish" or "tanh" or "softmax";
    }

    private static InvalidDataException Invalid() => new(TensorProgram.Incomplete);
}
