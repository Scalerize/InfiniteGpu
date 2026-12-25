using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram VariationalSpeech()
    {
        int flows = Count("flow.flows.", ".conv_pre.weight");
        int hidden = (int)Shape("text_encoder.embed_tokens.weight", 2)[1];
        var pre = Shape("decoder.conv_pre.weight", 3);
        int width = (int)pre[1];
        Dimension("num_hidden_layers", Count("text_encoder.encoder.layers.", ".attention.q_proj.weight"));
        Dimension("prior_encoder_num_flows", flows);
        Dimension("hidden_size", hidden);
        Dimension("flow_size", width);
        Dimension("upsample_initial_channel", pre[0]);
        var config = VocoderConfiguration.Read(_config) with
        {
            PriorEncoderNumFlows = flows, FlowSize = width, UpsampleInitialChannel = (int)pre[0]
        };
        var geometry = config.Geometry();
        if (config.PriorEncoderNumWavenetLayers > _tensors.Count || pre[2] != 7)
            throw new NotSupportedException(TensorProgram.Incomplete);

        Require("text_encoder.project", hidden, 2 * width, 1);
        for (int i = 0; i < flows; ++i)
        {
            string root = $"flow.flows.{i}.";
            Require(root + "conv_pre", width / 2, hidden, 1);
            Require(root + "conv_post", hidden, width / 2, 1);
            for (int layer = 0; layer < config.PriorEncoderNumWavenetLayers; ++layer)
            {
                Require(root + $"wavenet.in_layers.{layer}", hidden, 2 * hidden, config.WavenetKernelSize);
                Require(root + $"wavenet.res_skip_layers.{layer}", hidden,
                    layer + 1 == config.PriorEncoderNumWavenetLayers ? hidden : 2 * hidden, 1);
            }
        }

        int input = config.UpsampleInitialChannel;
        for (int i = 0; i < config.UpsampleRates.Length; i++)
        {
            int channels = geometry.Bands![flows + 2 + i].Channels;
            Require($"decoder.upsampler.{i}", input, channels, config.UpsampleKernelSizes[i], true);
            for (int j = 0; j < geometry.Residuals; ++j)
            {
                string key = $"decoder.resblocks.{i * geometry.Residuals + j}.";
                for (int k = 0; k < config.ResblockDilationSizes[j].Length; ++k)
                {
                    Require(key + $"convs1.{k}", channels, channels, config.ResblockKernelSizes[j]);
                    Require(key + $"convs2.{k}", channels, channels, config.ResblockKernelSizes[j]);
                }
            }
            input = channels;
        }
        Require("decoder.conv_post", input, 1, 7);
        return Model("vits", "text-to-audio");

        void Require(string path, int source, int target, int kernel, bool transpose = false)
        {
            var layer = CodecConvolution(path + ".", Planning.CodecOperation.Input, source, 1, false, "", transpose);
            if (layer.Width != target || layer.Kernel != kernel) throw new NotSupportedException(TensorProgram.Incomplete);
        }
    }
}
