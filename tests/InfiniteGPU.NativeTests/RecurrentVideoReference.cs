using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

/// <summary>Independent recurrence in scalar arithmetic. Convolves each group separately on a
/// complete frame batch and explicitly normalizes the results, without the production paths.</summary>
internal sealed class RecurrentVideoReference(StageContext stage, RecurrentVideoGeometry model)
{
    private readonly ModelWeights _weights = stage.Weights;

    internal float[] Probabilities()
    {
        using var scope = NewDisposeScope();
        const int frames = 24;
        var source = VideoInput.Sample(stage, frames, model.ImageSize);
        var indices = Enumerable.Range(0, model.NumFrames).Select(i => model.Sampling == FrameSampling.First
            ? (long)Math.Min(i, frames - 1) : (long)i * frames / model.NumFrames).ToArray();
        var pixels = source.index_select(0, tensor(indices));
        var state = F.max_pool2d(Conv(pixels, model.Stem, model.StemNorm, 2).relu(), 3, 2, 1);
        foreach (var b in model.Backbone)
        {
            string key = b.Prefix;
            var skip = _weights.Has(key + "downsample.0.weight")
                ? Conv(state, key + "downsample.0", key + "downsample.1", b.Stride) : state;
            var x = Conv(state, key + "conv1", key + "bn1", b.Bottleneck ? 1 : b.Stride).relu();
            x = Conv(x, key + "conv2", key + "bn2", b.Bottleneck ? b.Stride : 1, b.Groups);
            if (b.Bottleneck) x = Conv(x.relu(), key + "conv3", key + "bn3", 1);
            state = (x + skip).relu();
        }
        var sequence = Neural.Floats(state.mean([2, 3]));
        for (int i = 0; i < model.Recurrent.Length; ++i) sequence = Recurrence(sequence, model.Recurrent[i], i);
        var layer = model.Recurrent[^1];
        var features = new float[layer.OutputWidth];
        for (int d = 0; d < features.Length; ++d)
        {
            if (model.Pooling == TemporalPooling.Hidden)
            {
                int row = d < layer.ProjectionWidth ? model.NumFrames - 1 : 0;
                features[d] = sequence[row * features.Length + d];
            }
            else
            {
                for (int t = 0; t < model.NumFrames; ++t) features[d] += sequence[t * features.Length + d] / model.NumFrames;
                if (features[d] < 0) features[d] *= model.NegativeSlope;
            }
        }
        var logits = _weights.Linear(tensor(features), model.Classifier!);
        return Neural.Floats(logits.softmax(-1));
    }

    private Tensor Conv(Tensor input, string name, string norm, int stride, int groups = 1)
    {
        var kernel = _weights[name + ".weight"];
        var xs = input.chunk(groups, 1);
        var kernels = kernel.chunk(groups);
        long padding = kernel.size(-1) / 2;
        var results = new Tensor[groups];
        for (int g = 0; g < groups; ++g)
            results[g] = F.conv2d(xs[g], kernels[g], null, [stride, stride], [padding, padding]);
        var x = cat(results, 1);
        Tensor Value(string suffix) => _weights[norm + suffix].view(1, -1, 1, 1);
        return (x - Value(".running_mean")) / (Value(".running_var") + 1e-5).sqrt() * Value(".weight") + Value(".bias");
    }

    private float[] Recurrence(float[] input, VideoRecurrence layer, int index)
    {
        var output = new float[model.NumFrames * layer.OutputWidth];
        Direction(false);
        if (layer.Bidirectional) Direction(true);
        return output;

        void Direction(bool reverse)
        {
            string suffix = "_l" + index + (reverse ? "_reverse" : "");
            float[] Read(string name) => _weights.Optional(model.Lstm + name + suffix) is { } t ? Neural.Floats(t) : [];
            var a = Read("weight_ih");
            var b = Read("weight_hh");
            var p = Read("weight_hr");
            var ba = Read("bias_ih");
            var bb = Read("bias_hh");
            int width = layer.HiddenWidth;
            var cell = new double[width];
            var hidden = new double[layer.ProjectionWidth];
            var states = new double[width];
            var gates = new double[4 * width];
            for (int i = 0; i < model.NumFrames; ++i)
            {
                int t = reverse ? model.NumFrames - 1 - i : i;
                for (int k = 0; k < gates.Length; ++k)
                {
                    double total = ba.Length == 0 ? 0 : ba[k] + bb[k];
                    for (int j = 0; j < layer.InputWidth; ++j)
                        total += a[k * layer.InputWidth + j] * (double)input[t * layer.InputWidth + j];
                    for (int j = 0; j < hidden.Length; ++j) total += b[k * hidden.Length + j] * hidden[j];
                    gates[k] = total;
                }
                for (int j = 0; j < width; ++j)
                {
                    cell[j] = cell[j] * Sigmoid(gates[width + j]) + Sigmoid(gates[j]) * Math.Tanh(gates[2 * width + j]);
                    states[j] = Sigmoid(gates[3 * width + j]) * Math.Tanh(cell[j]);
                }
                for (int j = 0; j < hidden.Length; ++j)
                {
                    double value = p.Length == 0 ? states[j] : 0;
                    for (int k = 0; p.Length != 0 && k < width; ++k) value += p[j * width + k] * states[k];
                    hidden[j] = value;
                    output[t * layer.OutputWidth + (reverse ? hidden.Length : 0) + j] = (float)value;
                }
            }
        }

        static double Sigmoid(double value) => 1 / (1 + Math.Exp(-value));
    }
}
