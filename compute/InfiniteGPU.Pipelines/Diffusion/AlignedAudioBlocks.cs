using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using Rotation = InfiniteGPU.Pipelines.Diffusion.CoupledAttention.Rotation;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Both directions must see the same inputs before either receives an update.</summary>
internal sealed class AlignedAudioBlocks(ModelWeights weights, CoupledAttention attention,
    Rotation audioTime, Rotation videoTime)
{
    internal sealed record Modulation(Tensor Audio, Tensor ToAudio, Tensor ToVideo);

    internal Modulation At(float sound, float visual)
    {
        Tensor Embed(float sigma, string root)
        {
            var features = DiffusionBlocks.TimeFeatures(tensor(sigma * 1000), 128);
            var first = weights.Linear(features, root + ".0").silu_();
            return weights.Linear(first, root + ".2").silu_();
        }
        Tensor Gates(Tensor own, Tensor other, string root) => cat([
            weights.Linear(own, root + "_affine").view(1, 4, -1),
            weights.Linear(other, root + "_gate").unsqueeze(1)], 1);

        var a = Embed(sound, "audio.t_embedder");
        var v = Embed(visual, "audio.video_t_embedder");
        return new(weights.Linear(a, "audio.t_block").view(1, 9, -1),
            Gates(a, v, "audio.av_audio"), Gates(v, a, "audio.av_video"));
    }

    private static Tensor Normalize(Tensor state) => nn.functional.layer_norm(state, [state.size(-1)], eps: 1e-5);

    internal void Update(int layer, Tensor audio, Tensor text, Tensor visual, Tensor delta, Modulation signals)
    {
        using var scope = NewDisposeScope();
        string root = $"audio.blocks.{layer}.";
        var controls = (signals.Audio + weights[root + "scale_shift_table"]).unbind(1);
        Tensor Condition(int offset) =>
            Normalize(audio).mul_(1 + controls[offset + 1]).add_(controls[offset]);

        var input = Condition(0);
        audio.add_(attention.Gated(input, input, root + "attn.", audioTime, audioTime).mul_(controls[2]));
        audio.add_(attention.Gated(Condition(3), text, root + "cross_attn.").mul_(controls[5]));
        Exchange(root + "av_cross_attn.", audio, visual, delta, signals);
        var feed = Neural.Activate(weights.Linear(Condition(6), root + "mlp.fc1"), "gelu_new");
        audio.add_(weights.Linear(feed, root + "mlp.fc2").mul_(controls[8]));
    }

    private void Exchange(string root, Tensor audio, Tensor visual, Tensor delta, Modulation signals)
    {
        using var scope = NewDisposeScope();
        var a = (signals.ToAudio + weights[root + "audio_table"]).unbind(1);
        var v = (signals.ToVideo + weights[root + "video_table"]).unbind(1);
        var sound = Normalize(audio);
        var image = Normalize(visual + delta);
        static Tensor Adjust(Tensor input, Tensor[] factors, int offset) =>
            input.mul(1 + factors[offset]).add_(factors[offset + 1]);

        var audioDelta = attention.Gated(Adjust(sound, a, 2), Adjust(image, v, 2),
            root + "to_audio.", audioTime, videoTime);
        var visualDelta = attention.Gated(Adjust(image, v, 0), Adjust(sound, a, 0),
            root + "to_video.", videoTime, audioTime);
        audio.add_(audioDelta.mul_(a[4]));
        delta.add_(visualDelta.mul_(v[4]));
    }
}
