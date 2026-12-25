using System.Numerics;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record ConformerConfiguration(int HiddenSize, int NumHiddenLayers, int NumAttentionHeads,
    int NumMelBins, int SubsamplingConvChannels, int SubsamplingFactor = 8, int SubsamplingConvStride = 2,
    bool ScaleInput = true, string HiddenAct = "silu", string SubsamplerHiddenAct = "relu")
{
    internal int SubsamplingLayers => BitOperations.Log2((uint)SubsamplingFactor);
    internal int SampleStep(int hop)
    {
        for (int i = 0; i < SubsamplingLayers; ++i) hop = checked(hop * SubsamplingConvStride);
        return hop;
    }
}

internal sealed class ConformerEncoder(StageContext stage, ConformerConfiguration config)
{
    internal Tensor Transform(Tensor input)
    {
        using var scope = NewDisposeScope();
        int from = Math.Max(0, stage.Start - 1), to = Math.Min(config.NumHiddenLayers, stage.End - 1);
        if (from >= to) return input;
        var layer = new ConformerLayer(stage, input, config.HiddenSize, config.NumAttentionHeads, config.HiddenAct);
        for (int i = from; i < to; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = layer.Transform(input, i);
            input.Dispose();
            input = next;
        }
        return input.MoveToOuterDisposeScope();
    }
}
