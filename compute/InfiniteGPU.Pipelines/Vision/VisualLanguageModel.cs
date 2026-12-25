using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record VisualLanguageConfiguration(ClipTower VisionConfig, DecoderConfig TextConfig, int ImageTokenId,
    int ScaleFactor, PatchPrompt? PatchPrompt = null);

internal sealed class VisualLanguageModel(StageContext stage, VisualLanguageConfiguration config)
{
    internal PipelineReply Run()
    {
        var vision = config.VisionConfig;
        var path = config.PatchPrompt ?? new PatchPrompt("model.vision_model.", "model.connector.modality_projection.proj",
            vision.NumHiddenLayers, vision.ImageSize / vision.PatchSize, config.ScaleFactor, vision.HiddenSize,
            config.TextConfig.HiddenSize, config.TextConfig.MaxPositionEmbeddings, config.ImageTokenId, false, vision.ImageSize);
        var blocks = new ClipBlocks(stage.Weights, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        bool video = stage.Task == "video-text-to-text";
        int frames = video ? stage.Limits.VideoFramesPerPrompt : 1;
        if (frames < 1 || (long)frames * path.Rows > path.Positions)
            throw new InvalidDataException("Too many frames for the decoder context.");
        using var patches = stage.Last ? empty(checked(frames * path.Rows), path.Width, ScalarType.Float32) : null;
        int processed = 0;
        if (source != null)
        {
            while (processed < frames && !source.End)
            {
                using var scope = NewDisposeScope();
                Encode(source.Read(1)[0], 1);
            }
            source.ExpectEnd();
        }
        else if (video)
            VideoInput.Visit(stage, frames, vision.ImageSize, FrameSampling.Uniform,
                (image, _, count) => Encode(blocks.Patches(image, path.Vision, vision, path.ChannelsLast), count));
        else
        {
            using var scope = NewDisposeScope();
            var image = new ImageProcessor(stage).Load(vision.ImageSize);
            Encode(blocks.Patches(image, path.Vision, vision, path.ChannelsLast), 1);
        }

        if (processed == 0 || processed != frames && (stage.Last || stage.Parameters.Partition?.Window == null))
            throw new InvalidDataException("Incomplete image prompt.");
        if (!stage.Last) return new(Format: "igpa");
        if (!stage.Runs(path.Boundary)) throw new InvalidDataException("Missing image decoder.");
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        var layout = MediaLayout.ForPatches(path, frames);
        string? text = stage.Parameters.Inputs.TryGetValue("prompt", out var question) ? question.GetString() : null;
        var spans = Enumerable.Repeat(new MediaSpan(path.Rows, -1), frames).ToArray();
        var ids = MediaPromptTokens.Encode(tokenizer, layout, layout.ResolveText(text), config.TextConfig.VocabSize, spans);
        return DenseGenerator.Generate(stage, config.TextConfig, tokenizer, ids, "model.text_model.", patches, path.Token);

        void Encode(Tensor x, int count)
        {
            if (stage.Start < path.Boundary)
            {
                if (x.dtype != ScalarType.Float32 || !x.shape.AsSpan().SequenceEqual([1L, path.SourceRows, path.Channels]))
                    throw new InvalidDataException("Incompatible visual patch tensor.");
                int start = Math.Max(0, stage.Start - 1), end = Math.Min(vision.NumHiddenLayers, stage.End - 1);
                for (int i = start; i < end; i++)
                {
                    stage.Cancellation.ThrowIfCancellationRequested();
                    var next = blocks.Layer(x, path.Vision + $"encoder.layers.{i}", vision);
                    x.Dispose();
                    x = next;
                }
                if (stage.Runs(path.Boundary - 1)) x = Project(x, path);
            }

            // Repeated samples share the encoding, keeping one ordered row group per requested frame.
            if (sink != null)
            {
                for (int i = 0; i < count; ++i) sink.Write(x);
            }
            else
            {
                if (x.dtype != ScalarType.Float32 || !x.shape.AsSpan().SequenceEqual([(long)path.Rows, path.Width]))
                    throw new InvalidDataException("Incompatible projected features.");
                for (int i = 0; i < count; ++i)
                    patches!.narrow(0, (processed + i) * path.Rows, path.Rows).copy_(x);
            }
            processed += count;
        }
    }

    private Tensor Project(Tensor x, PatchPrompt path)
    {
        using var scope = NewDisposeScope();
        var image = stage.Weights.Norm(x, path.Vision + "post_layernorm", config.VisionConfig.LayerNormEps);
        int side = path.Side, ratio = path.Ratio;
        if (ratio <= 0 || side % ratio != 0) throw new InvalidDataException("Invalid patch reduction factor.");
        var folded = image.view(side / ratio, ratio, side / ratio, ratio, path.Channels)
            .permute(0, 2, 1, 3, 4).reshape(path.Rows, -1);
        return stage.Weights.Linear(folded, path.Projection).MoveToOuterDisposeScope();
    }
}
