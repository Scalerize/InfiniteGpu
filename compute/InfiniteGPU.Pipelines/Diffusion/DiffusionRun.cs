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

/// <summary>Keep recurrent steps together when the denoiser fits on one worker.</summary>
internal static class DiffusionRun
{
    internal static PipelineReply Execute(StageContext stage)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(stage.Model, "model_index.json")));
        string family = DiffusionArchitecture.Read(config.RootElement);
        var limits = stage.Limits;
        var size = family == DiffusionArchitecture.Stable
            ? new RenderSize(limits.DiffusionImageWidth, limits.DiffusionImageHeight, 1)
            : new RenderSize(limits.DiffusionVideoWidth, limits.DiffusionVideoHeight, limits.DiffusionVideoFrames);
        if (size.Width > limits.MaxImageSide || size.Height > limits.MaxImageSide ||
            (long)size.Width * size.Height > limits.MaxImagePixels || size.Frames > limits.MaxVideoFrames ||
            size.Frames > 1 && ((size.Width | size.Height) & 1) != 0 || !double.IsFinite(limits.DiffusionGuidance))
            throw new InvalidDataException("Invalid render dimensions or guidance.");
        IDiffusionModel model = family switch
        {
            DiffusionArchitecture.Stable when stage.Task is "text-to-image" or "image-to-image" => new StableModel(stage, size),
            DiffusionArchitecture.Video when stage.Task == "image-to-video" => new StableModel(stage, size),
            DiffusionArchitecture.Wan when stage.Task is "text-to-video" or "image-to-video" => new WanModel(stage, size),
            _ => throw new NotSupportedException("Unsupported diffusion model and task.")
        };
        Tensor[] state;
        int predict = model.DenoiseBlock;
        int final = checked(predict + model.DecoderBlocks);
        if (predict < 1 || stage.Start > final || stage.Last != stage.Runs(final))
            throw new InvalidDataException("Invalid diffusion schedule.");
        if (stage.Start < predict) state = model.Condition();
        else
        {
            using var input = new ActivationStream(stage, false);
            state = model.Resume(input, stage.Start == predict);
            input.ExpectEnd();
        }

        if (stage.Runs(predict))
        {
            ulong seed = (ulong)(limits.DiffusionSeed ?? Random.Shared.NextInt64());
            using var random = new Generator(seed, CPU);
            var latents = model.Denoise(state, random);
            foreach (var t in state) t.Dispose();
            state = [latents];
        }
        if (stage.End > predict + 1)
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
}
