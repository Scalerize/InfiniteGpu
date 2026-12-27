using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Extract an intermediate hidden state with the same delta-rule and
/// causal operators as the standalone language model. Only unpadded rows travel.</summary>
internal sealed class RecurrentVideoPrompts(StageContext stage, DecoderConfig config, WanVideoCodec codec)
{
    // ChatML framing of the exported tokenizer and the system instruction from
    // FastVideo's PAN2 text stage (Licenses/FastVideo.txt). No template is evaluated.
    private const string Prefix = "<|im_start|>system\nYou are a helpful assistant. Generate the video with the following instructions.<|im_end|>\n";
    private const string Header = "<|im_start|>user\n";
    private const string Suffix = "<|im_end|>\n<|im_start|>assistant\n<think>\n";
    private bool Image => stage.Task == "image-to-video";
    private int Maximum => Math.Min(stage.Limits.DiffusionTextLength, ParallelVideo.MaximumPrompt);
    internal int Layers => config.NumHiddenLayers - ParallelVideo.SkipLayers;

    private (Tensor Text, int Prefix) Embed()
    {
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        using var table = stage.Weights.Section("text_encoder.embed_tokens.");
        string prompt = stage.Parameters.Inputs.ContainsKey("prompt") ? stage.Text("prompt").Trim() : "";
        var ids = tokenizer.Ids(Prefix + Header + prompt + Suffix);
        var header = tokenizer.Ids(Header);
        int start = ids.AsSpan().IndexOf(header);
        int prefix = start + header.Length;
        if (start < 0 || header.Length == 0 || prefix > ParallelVideo.MaximumPrefix)
            throw new InvalidDataException("Unexpected causal video prompt template.");
        if (ids.Length > Maximum + prefix) ids = ids[..(Maximum + prefix)];
        return (table.Lookup("text_encoder.embed_tokens", ids).unsqueeze(0), prefix);
    }

    internal Tensor[] Read(ActivationStream input, bool final)
    {
        var limit = ActivationLimit.Floats(3, Maximum + (final ? 0 : ParallelVideo.MaximumPrefix), config.HiddenSize);
        var parts = new List<ActivationLimit> { limit };
        if (Image) parts.Add(codec.ReferenceLimit);
        if (!final) parts.Add(ActivationLimit.Integers());
        var state = input.ReadBounded([.. parts]);
        _ = Validate(state, final);
        return state;
    }

    internal int Validate(Tensor[] state, bool final)
    {
        if (state.Length != (Image ? 2 : 1) + (final ? 0 : 1) || Layers <= 0 ||
            config.Delta is not { Prefix: "text_encoder." })
            throw new InvalidDataException("Unexpected recurrent conditioning state.");
        int prefix = final ? 0 : state[^1].item<int>();
        if (prefix < (final ? 0 : 1) || prefix > ParallelVideo.MaximumPrefix ||
            state[0].dtype != ScalarType.Float32 || state[0].shape is not [1, var length, var width] ||
            width != config.HiddenSize || length <= prefix || length > Maximum + prefix ||
            Image && (state[1].dtype != ScalarType.Float32 || !state[1].shape.AsSpan().SequenceEqual(codec.Latent(1))))
            throw new InvalidDataException("Invalid caption or reference latent dimensions.");
        return prefix;
    }

    internal Tensor[] Encode()
    {
        using var scope = NewDisposeScope();
        int start = Math.Max(0, stage.Start - 1), end = Math.Min(Layers, stage.End - 1);
        Tensor[] state;
        if (stage.First)
        {
            var (text, prefix) = Embed();
            state = Image ? [text, codec.EncodeReference(fill: true, roundCrop: true), tensor(prefix)] : [text, tensor(prefix)];
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            state = Read(input, final: false);
            input.ExpectEnd();
        }

        int crop = Validate(state, final: false);
        if (end > start) state[0] = VideoFeatureTower.Transform(stage, config, state[0], start, end);
        if (end == Layers)
        {
            state[0] = state[0].narrow(1, crop, state[0].size(1) - crop).contiguous();
            state = state[..^1];
            Validate(state, final: true);
        }
        foreach (var t in state) t.MoveToOuterDisposeScope();
        return state;
    }
}
