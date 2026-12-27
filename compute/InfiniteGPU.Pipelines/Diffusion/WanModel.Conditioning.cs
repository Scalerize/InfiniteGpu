using System.Net;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanModel
{
    public Tensor[] Condition() => Condition(null);

    public Tensor[] Condition(PromptProjection? projection)
    {
        var config = _text ?? throw new InvalidDataException("Missing diffusion text configuration.");
        var prompts = new DiffusionPrompts(stage, config, TextLength, _dit.TextDim, DenoiseBlock,
            Truncate: _dit.NativeProcessing, PadTokens: false, Projection: projection);
        return prompts.Encode(Prompts, stage.Task != "image-to-video" ? null :
            new(() => _codec.EncodeReference(_dit.NativeProcessing), _codec.ReferenceLimit, _codec.Latent(1)));
    }

    private (string Prompt, string Negative) Prompts()
    {
        string prompt = stage.Parameters.Inputs.ContainsKey("prompt") ? stage.Text("prompt").Trim() : "";
        if (!_dit.NativeProcessing) return (prompt, "");
        prompt = string.Join(' ', WebUtility.HtmlDecode(WebUtility.HtmlDecode(prompt.Normalize()))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (prompt, _dit.VideoStreams switch
        {
            { Paired: true } => DepthPrompt,
            { Causal: true } => "",
            _ => _dit.DefaultNegativePrompt ?? ""
        });
    }

    private ActivationLimit[] PromptLimits()
    {
        var prompt = ActivationLimit.Floats(3, 2L * TextLength, _dit.TextDim);
        return stage.Task == "image-to-video" ? [prompt, _codec.ReferenceLimit] : [prompt];
    }

    public Tensor[] ResumePhase(ActivationStream input) =>
        Phase(new FlowSolver(Schedule, stage.Limits.DiffusionSteps)).Read(input, PromptLimits(), _codec.Latent(Frames));

    public Tensor[] Resume(ActivationStream input, bool predict) =>
        predict ? input.ReadBounded(PromptLimits()) : _codec.Resume(input, LastDenoiseBlock);
}
