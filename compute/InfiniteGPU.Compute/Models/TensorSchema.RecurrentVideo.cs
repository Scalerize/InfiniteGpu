using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? RecurrentVideo()
    {
        if (Prefix("weight_ih_l0") is not { } lstm) return null;
        string? named = Prefix("layer1.0.conv1.weight");
        string? root = named ?? Prefix("4.0.conv1.weight");
        if (root == null) return null;
        var binding = new VideoBinding(_tensors, root, named == null);
        var (stemWidth, kernel) = binding.Stem();
        var layers = binding.Backbone(stemWidth, Number("image_size"), VideoStrides());
        var recurrent = binding.Temporal(lstm, layers[^1].OutputWidth);
        var (classifier, classes) = binding.Classifier(recurrent[^1].OutputWidth);
        string? Setting(string field) => _config.TryGetProperty(field, out var item) &&
            item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        var sampling = Setting("frame_sampling") switch
        {
            "first" => FrameSampling.First,
            "uniform" => FrameSampling.Uniform,
            _ => throw new NotSupportedException(TensorProgram.Missing)
        };
        var pooling = Setting("temporal_pooling") switch
        {
            "last" => TemporalPooling.Last,
            "mean" => TemporalPooling.Mean,
            "max" => TemporalPooling.Max,
            "hidden" => TemporalPooling.Hidden,
            _ => throw new NotSupportedException(TensorProgram.Missing)
        };
        var activation = Setting("classifier_activation") switch
        {
            null or "identity" => ClassifierActivation.Identity,
            "relu" => ClassifierActivation.Relu,
            "leaky_relu" => ClassifierActivation.LeakyRelu,
            "tanh" => ClassifierActivation.Tanh,
            "gelu" => ClassifierActivation.Gelu,
            _ => throw new NotSupportedException(TensorProgram.Unknown)
        };
        var slope = _config.TryGetProperty("negative_slope", out var value) ? value.GetSingle() : .01f;
        var video = new RecurrentVideoGeometry(Number("image_size"), Number("num_frames"), sampling, pooling,
            activation, slope, binding.StemName, binding.StemNorm, stemWidth, kernel, layers, lstm, recurrent, classifier, classes);
        video.Validate();
        Dimension("num_lstm_layers", recurrent.Length);
        if (classifier != null) Dimension("num_labels", classes);
        Resolved["recurrent_video"] = JsonSerializer.SerializeToNode(video, RecurrentVideoGeometry.Options);
        return classifier == null ? Model(RecurrentVideoGeometry.Implementation, "video-feature-extraction") :
            Model(RecurrentVideoGeometry.Implementation, "video-classification", "video-feature-extraction");
    }

    private int[]? VideoStrides()
    {
        if (!_config.TryGetProperty("stage_strides", out var source)) return null;
        if (source.ValueKind != JsonValueKind.Array) throw new NotSupportedException(TensorProgram.Incomplete);
        var strides = source.EnumerateArray().Select(v => v.GetInt32()).ToArray();
        if (strides.Any(s => s is not (1 or 2))) throw new NotSupportedException(TensorProgram.Unknown);
        return strides;
    }

    private sealed class VideoBinding(Dictionary<string, WeightSlice> source, string root, bool sequential)
    {
        private readonly Dictionary<string, WeightSlice> _weights = source.Values
            .Where(s => !s.Name.EndsWith(".num_batches_tracked", StringComparison.Ordinal))
            .ToDictionary(s => s.Name, StringComparer.Ordinal);

        public string StemName => root + (sequential ? "0" : "conv1");
        public string StemNorm => root + (sequential ? "1" : "bn1");

        public (int Width, int Kernel) Stem()
        {
            int kernel = Size(StemName + ".weight", 2);
            return (Conv(StemName, StemNorm, 3, kernel), kernel);
        }

        public VideoResidual[] Backbone(int width, int imageSize, int[]? strides)
        {
            if (imageSize < 1) throw new NotSupportedException(TensorProgram.Missing);
            int side = checked((imageSize + 3) / 4);
            var layers = new List<VideoResidual>();
            int group = 0;
            while (true)
            {
                string prefix = sequential ? $"{root}{group + 4}." : $"{root}layer{group + 1}.";
                if (!_weights.ContainsKey(prefix + "0.conv1.weight")) break;
                if (strides != null && group >= strides.Length) throw Invalid();
                int step = strides?[group] ?? (group == 0 ? 1 : 2);
                for (int i = 0; _weights.ContainsKey($"{prefix}{i}.conv1.weight"); ++i)
                {
                    var path = Residual($"{prefix}{i}.", width, side, i == 0 ? step : 1);
                    layers.Add(path);
                    width = path.OutputWidth;
                    side = path.Side;
                }
                ++group;
            }
            if (layers.Count == 0 || strides != null && group != strides.Length) throw Invalid();
            return layers.ToArray();
        }

        private VideoResidual Residual(string layer, int width, int side, int stride)
        {
            bool bottleneck = _weights.ContainsKey(layer + "conv3.weight");
            int hidden = Conv(layer + "conv1", layer + "bn1", width, bottleneck ? 1 : 3);
            int groupWidth = Size(layer + "conv2.weight", 1);
            if (hidden % groupWidth != 0 || !bottleneck && groupWidth != hidden) throw Invalid();
            if (Conv(layer + "conv2", layer + "bn2", groupWidth, 3) != hidden) throw Invalid();
            int output = bottleneck ? Conv(layer + "conv3", layer + "bn3", hidden, 1) : hidden;
            if (_weights.ContainsKey(layer + "downsample.0.weight"))
            {
                if (Conv(layer + "downsample.0", layer + "downsample.1", width, 1) != output) throw Invalid();
            }
            else if (width != output || stride != 1) throw Invalid();
            return new(layer, width, hidden, output, hidden / groupWidth, side, stride, bottleneck);
        }

        public VideoRecurrence[] Temporal(string prefix, int input)
        {
            var layers = new List<VideoRecurrence>();
            for (int i = 0; _weights.ContainsKey($"{prefix}weight_ih_l{i}"); ++i)
            {
                int gates = Size($"{prefix}weight_ih_l{i}");
                int projection = Size($"{prefix}weight_hh_l{i}", 1);
                if (gates % 4 != 0 || projection > gates / 4) throw Invalid();
                bool reverse = _weights.ContainsKey($"{prefix}weight_ih_l{i}_reverse");
                var layer = new VideoRecurrence(input, gates / 4, projection, reverse);
                Direction($"_l{i}");
                if (reverse) Direction($"_l{i}_reverse");
                layers.Add(layer);
                input = layer.OutputWidth;

                void Direction(string suffix)
                {
                    Expect(prefix + "weight_ih" + suffix, gates, input);
                    Expect(prefix + "weight_hh" + suffix, gates, projection);
                    if (projection != layer.HiddenWidth)
                        Expect(prefix + "weight_hr" + suffix, projection, layer.HiddenWidth);
                    if (!_weights.ContainsKey(prefix + "bias_ih" + suffix)) return;
                    Expect(prefix + "bias_ih" + suffix, gates);
                    Expect(prefix + "bias_hh" + suffix, gates);
                }
            }
            if (layers.Count == 0) throw Invalid();
            return layers.ToArray();
        }

        public (string? Name, int Classes) Classifier(int width)
        {
            if (_weights.Count == 0) return (null, 0);
            var candidates = _weights.Values.Where(t => t.Name.EndsWith(".weight", StringComparison.Ordinal) &&
                t.Dimensions.Length == 2 && t.Dimensions[1] == width).ToArray();
            if (candidates.Length != 1) throw Invalid();
            string name = candidates[0].Name[..^7];
            int classes = Size(name + ".weight");
            Expect(name + ".weight", classes, width);
            if (_weights.ContainsKey(name + ".bias")) Expect(name + ".bias", classes);
            if (_weights.Count != 0) throw Invalid();
            return (name, classes);
        }

        private int Conv(string kernel, string norm, int input, int size)
        {
            int width = Size(kernel + ".weight");
            Expect(kernel + ".weight", width, input, size, size);
            if (_weights.ContainsKey(kernel + ".bias")) Expect(kernel + ".bias", width);
            Expect(norm + ".weight", width);
            Expect(norm + ".bias", width);
            Expect(norm + ".running_mean", width);
            Expect(norm + ".running_var", width);
            return width;
        }

        private int Size(string name, int axis = 0)
        {
            if (!_weights.TryGetValue(name, out var t) || t.Dimensions.Length <= axis ||
                t.Dimensions[axis] is < 1 or > int.MaxValue) throw Invalid();
            return (int)t.Dimensions[axis];
        }

        private void Expect(string name, params long[] axes)
        {
            if (!_weights.Remove(name, out var tensor)) throw Invalid();
            tensor.Validate(new TensorShape(name, axes));
        }

        private static NotSupportedException Invalid() => new(TensorProgram.Incomplete);
    }
}
