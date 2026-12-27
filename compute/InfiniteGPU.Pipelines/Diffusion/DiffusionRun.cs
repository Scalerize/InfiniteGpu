using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal readonly record struct RenderSize(int Width, int Height, int Frames);

internal interface IDiffusionModel
{
    int DenoiseBlock => 1;
    int DecoderBlocks => 1;
    Tensor[] Condition();
    Tensor[] Resume(ActivationStream input, bool predict);
    Tensor Denoise(Tensor[] conditioning, Generator generator);
    Tensor Decode(Tensor latents);
}

internal interface IGuidedDenoiser
{
    Contracts.Models.PipelineGuidance Profile();
    void ServeNegative(GuidanceExchange exchange);
}

internal interface IProjectedPrompts
{
    Tensor[] Condition(PromptProjection? projection);
}

/// <summary>Noise phases share a trajectory but own independent weights.
/// Only the first phase creates random samples.</summary>
internal interface IPhasedDenoiser
{
    int LastDenoiseBlock { get; }
    Tensor[] ResumePhase(ActivationStream input);
    Tensor[] DenoisePhase(Tensor[] state, Generator? generator);
}

/// <summary>Keep recurrent steps together when the denoiser fits on one worker.</summary>
internal static class DiffusionRun
{
    internal static PipelineReply Execute(StageContext stage)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(stage.Model, "model_index.json")));
        string family = DiffusionArchitecture.Read(config.RootElement);
        var limits = stage.Limits;
        if (limits.Adapter is { } adapter)
        {
            var (selector, selected) = adapter.Pin();
            var pins = limits.PinnedComponents;
            if (!DiffusionArchitecture.SupportsAdapter(family) || pins == null ||
                !pins.TryGetValue(selector, out string? pin) ||
                !string.Equals(pin, selected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The selected adapter and pinned base differ.");
        }
        var size = family == DiffusionArchitecture.Stable
            ? new RenderSize(limits.DiffusionImageWidth, limits.DiffusionImageHeight, 1)
            : new RenderSize(limits.DiffusionVideoWidth, limits.DiffusionVideoHeight, limits.DiffusionVideoFrames);
        if (size.Width > limits.MaxImageSide || size.Height > limits.MaxImageSide ||
            (long)size.Width * size.Height > limits.MaxImagePixels || size.Frames > limits.MaxVideoFrames ||
            size.Frames > 1 && ((size.Width | size.Height) & 1) != 0 || !double.IsFinite(limits.DiffusionGuidance))
            throw new InvalidDataException("Invalid render dimensions or guidance.");
        double? boundary = family == DiffusionArchitecture.Wan ? DiffusionArchitecture.Boundary(config.RootElement) : null;
        var plan = ReadPlan(stage, boundary);
        IDiffusionModel model = family switch
        {
            DiffusionArchitecture.Stable when stage.Task is "text-to-image" or "image-to-image" => new StableModel(stage, size),
            DiffusionArchitecture.Video when stage.Task == "image-to-video" => new StableModel(stage, size),
            DiffusionArchitecture.TemporalUnet when stage.Task == "text-to-video" => new StableModel(stage, size),
            DiffusionArchitecture.CogVideo when stage.Task == "text-to-video" => new CogVideoModel(stage, size),
            DiffusionArchitecture.Hunyuan or DiffusionArchitecture.GlyphVideo when stage.Task == "text-to-video" =>
                new HunyuanVideoModel(stage, size, family == DiffusionArchitecture.GlyphVideo),
            DiffusionArchitecture.Sana when stage.Task == "text-to-video" => new SanaVideoModel(stage, size),
            DiffusionArchitecture.Packed when stage.Task == "text-to-video" => new PackedVideoModel(stage, size),
            DiffusionArchitecture.Ltx when stage.Task == "text-to-video" => new LtxVideoModel(stage, size),
            DiffusionArchitecture.Parallel when stage.Task is "text-to-video" or "image-to-video" =>
                new ParallelVideoModel(stage, size),
            DiffusionArchitecture.Wan when stage.Task is "text-to-video" or "image-to-video" =>
                new WanModel(stage, size, boundary, plan),
            _ => throw new NotSupportedException("Unsupported diffusion model and task.")
        };
        Tensor[] state;
        int predict = model.DenoiseBlock;
        var phases = model as IPhasedDenoiser;
        int last = phases?.LastDenoiseBlock ?? predict;
        int final = checked(last + model.DecoderBlocks);
        if (predict < 1 || last < predict || stage.Start > final || stage.Last != stage.Runs(final) ||
            plan != null && (plan.First != predict || plan.Last != last || plan.Blocks != final + 1))
            throw new InvalidDataException("Invalid diffusion schedule.");
        if (stage.Guidance is { } guidance)
        {
            if (model is not IGuidedDenoiser guided || stage.Start < predict || stage.Start > last)
                throw new InvalidDataException("This block cannot split its guidance.");
            guidance.Begin(guided.Profile());
            if (guidance.Negative)
            {
                guided.ServeNegative(guidance);
                guidance.Complete();
                return new(Format: "guidance");
            }
        }
        if (stage.Section != null)
        {
            if (stage.End > predict || model is not IProjectedPrompts projected || plan?.Prompt == null)
                throw new InvalidDataException("The selected block cannot project video conditioning.");
            state = projected.Condition(plan.Prompt);
        }
        else if (stage.Start < predict) state = model.Condition();
        else
        {
            using var input = new ActivationStream(stage, false);
            state = stage.Start > predict && stage.Start <= last
                ? phases!.ResumePhase(input) : model.Resume(input, stage.Start == predict);
            input.ExpectEnd();
        }

        if (stage.End > predict && stage.Start <= last)
        {
            using var random = stage.Runs(predict)
                ? new Generator((ulong)(limits.DiffusionSeed ?? Random.Shared.NextInt64()), CPU) : null;
            Tensor[] next = last > predict ? phases!.DenoisePhase(state, random) : [model.Denoise(state, random!)];
            stage.Guidance?.Complete();
            foreach (var t in state) t.Dispose();
            state = next;
        }
        if (stage.End > last + 1)
        {
            if (state.Length != 1) throw new InvalidDataException("Expected one decoder activation.");
            var decoded = model.Decode(state[0]);
            state[0].Dispose();
            state = [decoded];
        }
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            output.Write(state);
            return new(Format: "igpa");
        }
        if (state.Length != 1) throw new InvalidDataException("Incomplete diffusion schedule.");
        return RenderOutput.Write(stage, state[0], size, family != DiffusionArchitecture.Stable);
    }

    private static DenoisingPlan? ReadPlan(StageContext stage, double? boundary)
    {
        if (stage.Parameters.Partition is not { } partition ||
            !File.Exists(Path.Combine(stage.Model, DenoisingPlan.Name))) return null;
        var plan = Configuration.Read<DenoisingPlan>(stage.Model, DenoisingPlan.Name);
        if (stage.Parameters.Pipeline.Runtime != PipelineBundle.ComponentRuntime ||
            plan.Version != Compute.Planning.DenoisingStack.ExpertVersion || plan.Boundary != boundary ||
            plan.Start != stage.Start || plan.End != stage.End || plan.Blocks != partition.ValidateStages() ||
            plan.Prompt?.Section != stage.Section || plan.Boundary == null && plan.Prompt == null ||
            plan.Adapted != (stage.Limits.Adapter != null))
            throw new InvalidDataException("The denoising plan differs from this assignment.");
        return plan;
    }
}
