using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

/// <summary>Tiny grouped and conventional residual paths with a projected bidirectional variant.</summary>
internal static class RecurrentVideoFixture
{
    private sealed record Description(string ModelType, int ImageSize, int NumFrames, string FrameSampling,
        string TemporalPooling, string ClassifierActivation,
        [property: JsonPropertyName("id2label")] Dictionary<int, string> Labels);

    private sealed record Processor(bool DoNormalize);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal static void Create(string directory, bool projected)
    {
        Directory.CreateDirectory(directory);
        var config = new Description("cnn_lstm", 32, projected ? 7 : 27, projected ? "uniform" : "first",
            projected ? "hidden" : "mean", projected ? "identity" : "leaky_relu", new() { [0] = "left", [1] = "right" });
        File.WriteAllBytes(Path.Combine(directory, "config.json"), JsonSerializer.SerializeToUtf8Bytes(config, Options));
        File.WriteAllBytes(Path.Combine(directory, "preprocessor_config.json"),
            JsonSerializer.SerializeToUtf8Bytes(new Processor(false), Options));

        using var scope = NewDisposeScope();
        using var random = new Generator(392, CPU);
        var tensors = new List<(WeightSlice Slice, Tensor Tensor)>();
        void Add(string name, params long[] axes)
        {
            var values = randn(axes, generator: random).mul_(.15f);
            if (axes.Length == 1) values.mul_(.2f);
            if (axes.Length == 1 && name.EndsWith(".weight", StringComparison.Ordinal)) values.add_(1);
            if (name.EndsWith(".running_var", StringComparison.Ordinal)) values.abs_().add_(.8f);
            tensors.Add((new(name, "", 0, values.numel() * sizeof(float), "F32", axes), values));
        }
        void Conv(string kernel, string norm, int input, int output, int size)
        {
            Add(kernel + ".weight", output, input, size, size);
            Add(norm + ".weight", output);
            Add(norm + ".bias", output);
            Add(norm + ".running_mean", output);
            Add(norm + ".running_var", output);
        }
        void PathBlock(string name, int input, int hidden, int output, int groups)
        {
            Conv(name + ".conv1", name + ".bn1", input, hidden, 1);
            Conv(name + ".conv2", name + ".bn2", hidden / groups, hidden, 3);
            Conv(name + ".conv3", name + ".bn3", hidden, output, 1);
            if (input != output) Conv(name + ".downsample.0", name + ".downsample.1", input, output, 1);
        }
        if (projected) Conv("encoder.conv1", "encoder.bn1", 3, 8, 3);
        else Conv("features.0", "features.1", 3, 8, 3);
        string first = projected ? "encoder.layer1" : "features.4";
        string second = projected ? "encoder.layer2" : "features.5";
        PathBlock(first + ".0", 8, 8, 12, 2);
        PathBlock(first + ".1", 12, 8, 12, 4);
        PathBlock(second + ".0", 12, 12, 16, 3);
        Conv(second + ".1.conv1", second + ".1.bn1", 16, 16, 3);
        Conv(second + ".1.conv2", second + ".1.bn2", 16, 16, 3);

        void Lstm(string suffix, int input, int hidden, int output, bool bias)
        {
            Add("temporal.weight_ih" + suffix, hidden * 4, input);
            Add("temporal.weight_hh" + suffix, hidden * 4, output);
            if (output != hidden) Add("temporal.weight_hr" + suffix, output, hidden);
            if (!bias) return;
            Add("temporal.bias_ih" + suffix, hidden * 4);
            Add("temporal.bias_hh" + suffix, hidden * 4);
        }
        if (projected)
        {
            foreach (string suffix in new[] { "", "_reverse" })
            {
                Lstm("_l0" + suffix, 16, 12, 6, true);
                Lstm("_l1" + suffix, 12, 9, 5, false);
            }
            Add("classifier.1.weight", 2, 10);
        }
        else
        {
            Lstm("_l0", 16, 8, 8, true);
            Add("fc.weight", 2, 8);
            Add("fc.bias", 2);
        }
        using var stream = File.Create(Path.Combine(directory, "model.safetensors"));
        stream.Write(HubClient.CompactHeader(tensors.Select(t => t.Slice).ToArray()));
        foreach (var t in tensors) stream.Write(t.Tensor.bytes);
    }
}
