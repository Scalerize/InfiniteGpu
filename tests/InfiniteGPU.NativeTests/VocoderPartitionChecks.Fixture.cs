using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

internal static partial class VocoderPartitionChecks
{
    // Hidden tensors only. This fixture intentionally contains no waveform projection.
    private static void Weights(string path, VitsConfiguration config)
    {
        Dictionary<string, Tensor> parameters = [];
        void Kernel(string key, int input, int output, int width) =>
            parameters.Add(key + ".weight", (rand(output, input, width) - .5) * .2);
        int hidden = config.HiddenSize;
        for (int i = 0; i < config.PriorEncoderNumFlows; i++)
        {
            string key = $"flow.flows.{i}.";
            Kernel(key + "conv_pre", config.FlowSize / 2, hidden, 1);
            Kernel(key + "conv_post", hidden, config.FlowSize / 2, 1);
            for (int j = 0; j < config.PriorEncoderNumWavenetLayers; j++)
            {
                Kernel(key + $"wavenet.in_layers.{j}", hidden, 2 * hidden, config.WavenetKernelSize);
                Kernel(key + $"wavenet.res_skip_layers.{j}", hidden,
                    j + 1 == config.PriorEncoderNumWavenetLayers ? hidden : 2 * hidden, 1);
            }
        }
        int channels = config.UpsampleInitialChannel;
        Kernel("decoder.conv_pre", config.FlowSize, channels, 7);
        int block = 0;
        for (int i = 0; i < config.UpsampleRates.Length; i++)
        {
            Kernel($"decoder.upsampler.{i}", channels / 2, channels, config.UpsampleKernelSizes[i]);
            channels /= 2;
            for (int j = 0; j < config.ResblockDilationSizes.Length; j++, block++)
                for (int k = 0; k < config.ResblockDilationSizes[j].Length; k++)
                    for (int p = 1; p <= 2; p++)
                        Kernel($"decoder.resblocks.{block}.convs{p}.{k}", channels, channels, config.ResblockKernelSizes[j]);
        }
        using var file = File.Create(Path.Combine(path, "model.safetensors"));
        file.Write(HubClient.CompactHeader(parameters.Select(pair =>
            new WeightSlice(pair.Key, "", 0, pair.Value.numel() * sizeof(float), "F32", pair.Value.shape)).ToArray()));
        foreach (var t in parameters.Values) file.Write(t.bytes);
    }
}
