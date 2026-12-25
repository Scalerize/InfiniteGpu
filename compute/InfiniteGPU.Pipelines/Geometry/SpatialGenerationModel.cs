using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Resume at any assigned image, generation or decoding block. Adjacent components in
/// the same lease pass tensors directly, without writing intermediate data to disk.</summary>
internal sealed class SpatialGenerationModel(StageContext stage, SpatialGeneration model)
{
    internal PipelineReply Run()
    {
        model.Validate();
        using var scope = NewDisposeScope();
        Tensor? condition = null;
        if (stage.Start < model.Image.Blocks)
        {
            condition = new SpatialImageEncoder(stage, model.Image, model.Expansion).Run();
            if (condition is null) return new(Format: "igpa");
        }
        Tensor? latent = null;
        // Multi-block stages release the input projection and each joint layer before
        // opening the velocity head and the three decoder towers.
        bool sequential = stage.MultiBlockStage;
        if (stage.Start < model.DecoderStart)
        {
            latent = new FlowGenerator(stage, model.Generator, sequential).Run(model.Image.Blocks, condition);
            if (latent is null) return new(Format: "igpa");
        }
        return new LiToDecoder(stage, model.Decoder, model.DecoderStart, sequential).Run(latent);
    }
}
