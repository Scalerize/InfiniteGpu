using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record AudioTower(bool EnableFusion = false, int NumMelBins = 64, string HiddenAct = "gelu",
    double LayerNormEps = 1e-5, string ProjectionHiddenAct = "relu");

internal sealed class AudioPatches(StageContext stage, WindowGeometry grid, AudioTower tower)
{
    private readonly ModelWeights _weights = stage.Weights;

    internal Tensor Embed()
    {
        using var scope = NewDisposeScope();
        var processor = Configuration.ReadOrDefault<AudioPatchSettings>(stage.Model, "preprocessor_config.json");
        processor.Validate(tower.NumMelBins);
        using var samples = WaveformSource.Open(stage, processor.SamplingRate,
            processor.InputWindow(stage.Limits.SpeechFrameTile));
        var mel = AudioPatchSpectrum.Read(samples, processor, tower.EnableFusion, stage.Limits.SpeechFrameTile,
            stage.Cancellation);
        int bands = tower.NumMelBins;
        int ratio = grid.Resolution / bands;
        long steps = checked(grid.Resolution * ratio);
        var x = BatchNorm(mel.transpose(1, 3), grid.Root + "batch_norm").transpose(1, 3);
        if (x.size(2) != steps)
            x = nn.functional.interpolate(x, [steps, bands], mode: InterpolationMode.Bicubic, align_corners: true);
        int channels = checked((int)x.size(1));
        x = x.reshape(1, channels * ratio, grid.Resolution, bands).transpose(2, 3)
            .reshape(1, channels, grid.Resolution, grid.Resolution);
        string prefix = grid.Root + "patch_embed.";
        long patch = _weights[prefix + "proj.weight"].size(-1);
        long[] padding = [(patch - grid.StrideY) / 2, (patch - grid.StrideX) / 2];
        Tensor Patches(Tensor input, string name, int width) => nn.functional.conv2d(input,
            _weights[prefix + name + ".weight"], _weights.Optional(prefix + name + ".bias"),
            [grid.StrideY, grid.StrideX * width], padding);
        var output = Patches(x.narrow(1, 0, 1), "proj", 1);
        if (tower.EnableFusion)
        {
            var local = Patches(x.narrow(1, 1, 3).reshape(3, 1, grid.Resolution, grid.Resolution), "mel_conv2d", 3);
            local = local.permute(1, 2, 0, 3).flatten(2).unsqueeze(0);
            local = nn.functional.pad(local, new long[] { 0, output.size(3) - local.size(3) });
            var combined = output + local;
            var near = Gate(combined, prefix + "fusion_model.local_att.", 0);
            var far = Gate(combined.mean([2, 3], keepdim: true), prefix + "fusion_model.global_att.", 1);
            var scale = near.add_(far).sigmoid();
            output = 2 * (output * scale + local * (1 - scale));
        }
        output = output.permute(0, 2, 3, 1);
        if (_weights.Has(prefix + "norm.weight")) output = _weights.Norm(output, prefix + "norm", tower.LayerNormEps);
        return output.MoveToOuterDisposeScope();
    }

    private Tensor BatchNorm(Tensor x, string root) =>
        nn.functional.batch_norm(x, _weights[root + ".running_mean"], _weights[root + ".running_var"],
            _weights[root + ".weight"], _weights[root + ".bias"], training: false);

    private Tensor Gate(Tensor x, string prefix, int start)
    {
        using var scope = NewDisposeScope();
        Tensor Layer(Tensor input, int i) => BatchNorm(nn.functional.conv2d(input, _weights[prefix + i + ".weight"],
            _weights.Optional(prefix + i + ".bias")), prefix + (i + 1));
        return Layer(Layer(x, start).relu_(), start + 3).MoveToOuterDisposeScope();
    }
}
