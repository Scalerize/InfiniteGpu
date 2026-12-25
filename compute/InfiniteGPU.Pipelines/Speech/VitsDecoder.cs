using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed partial class VitsModel
{
    private Tensor Coupling(Tensor input, int index)
    {
        using var scope = NewDisposeScope();
        var path = $"flow.flows.{index}";
        var halves = input.flip(1).chunk(2, 1);
        var x = Conv(halves[0], path + ".conv_pre");
        var output = zeros_like(x);
        var conditioning = Speaker(path + ".wavenet.cond_layer");
        long dilation = 1;
        int width = config.HiddenSize;
        for (int i = 0; i < config.PriorEncoderNumWavenetLayers; i++)
        {
            using var layer = NewDisposeScope();
            var hidden = Conv(x, $"{path}.wavenet.in_layers.{i}", dilation);
            if (conditioning is not null) hidden.add_(conditioning.narrow(1, 2 * width * i, 2 * width));
            dilation = checked(dilation * config.WavenetDilationRate);
            var gates = hidden.narrow(1, 0, width).tanh() * hidden.narrow(1, width, width).sigmoid();
            var skip = Conv(gates, $"{path}.wavenet.res_skip_layers.{i}");
            if (i + 1 < config.PriorEncoderNumWavenetLayers)
            {
                x.add_(skip.narrow(1, 0, width));
                output.add_(skip.narrow(1, width, width));
            }
            else output.add_(skip);
        }
        var corrected = halves[1] - Conv(output, path + ".conv_post");
        return cat([halves[0], corrected], 1).MoveToOuterDisposeScope();
    }

    private Tensor ProjectInput(Tensor input)
    {
        using var scope = NewDisposeScope();
        var x = Conv(input, "decoder.conv_pre");
        if (Speaker("decoder.cond") is { } speaker) x.add_(speaker);
        return x.MoveToOuterDisposeScope();
    }

    private Tensor Upsample(Tensor x, int i)
    {
        using var scope = NewDisposeScope();
        var path = $"decoder.upsampler.{i}";
        var weight = Kernel(path);
        int stride = config.UpsampleRates[i];
        var up = nn.functional.conv_transpose1d(nn.functional.leaky_relu(x, config.LeakyReluSlope),
            weight, _weights.Optional(path + ".bias"), stride, (weight.size(2) - stride) / 2);
        int kernels = config.ResblockDilationSizes.Length;
        Tensor? sum = null;
        for (int j = 0; j < kernels; j++)
        {
            using var residual = NewDisposeScope();
            var block = $"decoder.resblocks.{i * kernels + j}";
            var y = up;
            var dilations = config.ResblockDilationSizes[j];
            for (int k = 0; k < dilations.Length; k++)
            {
                using var iteration = NewDisposeScope();
                var z = Conv(nn.functional.leaky_relu(y, config.LeakyReluSlope), $"{block}.convs1.{k}", dilations[k]);
                var delta = Conv(nn.functional.leaky_relu(z, config.LeakyReluSlope), $"{block}.convs2.{k}");
                if (k == 0) y = (y + delta).MoveToOuterDisposeScope();
                else y.add_(delta);
            }
            if (sum is null) sum = y.MoveToOuterDisposeScope();
            else sum.add_(y);
        }
        return sum!.div_(kernels).MoveToOuterDisposeScope();
    }

    private Tensor FinalProjection(Tensor x)
    {
        using var scope = NewDisposeScope();
        var final = Conv(nn.functional.leaky_relu(x, 0.01), "decoder.conv_post");
        return final.tanh_().MoveToOuterDisposeScope();
    }
}
