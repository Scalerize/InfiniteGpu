using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class GatedVisionLanguage
{
    // Camera frames are independent after temporal patchification. Intermediate stages
    // can process only their assigned interval, but the text stage requires the complete timeline.
    private (Tensor? Matrix, MediaSpan[] Spans) Media(GatedDecoder decoder, bool video)
    {
        if (video && !model.SupportsVideo || model.VisionConfig is not { } tower)
            throw new InvalidDataException("A video token and visual tower are required.");
        int maximum = video ? model.VideoGroups(VideoFrames) : 1;
        int gridRows = stage.Limits.InputGridRows > 0 ? stage.Limits.InputGridRows : tower.Patches;
        bool embed = stage.Runs(model.Embedding);
        bool partial = stage.Parameters.Partition?.Window != null;
        if (partial && embed) throw new InvalidDataException("A partial video cannot start text generation.");

        using var output = embed ? null : new ActivationStream(stage, true);
        int hidden = model.TextConfig.HiddenSize;
        long capacity = Math.Min(model.TextConfig.MaxPositionEmbeddings, checked((long)maximum * tower.OutputRows(gridRows)));
        var projected = embed ? empty([capacity, hidden], ScalarType.Float32) : null;
        var encoder = new AxialPatchTower(stage, tower);
        var spans = new List<MediaSpan>();
        int next = partial ? -1 : 0, count = 0, timestamp = -1, offset = 0;
        if (stage.First && video) new AxialVideoInput(stage, tower).Visit(Process);
        else if (stage.First)
        {
            if (!File.Exists(Path.Combine(stage.Directory, "input.image"))) return EmptyImage();
            encoder.Photo(Process);
        }
        else
        {
            using var source = new ActivationStream(stage, false);
            var limit = stage.Start == model.Embedding
                ? ActivationLimit.Floats(2, tower.OutputRows(gridRows), hidden)
                : ActivationLimit.Floats(2, gridRows, tower.HiddenSize);
            while (!source.End)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var scope = NewDisposeScope();
                var frame = OptionalImage.Legacy(stage) ? source.Read(2) :
                    source.ReadBounded(limit, ActivationLimit.Integers(5));
                if (!video && count == 0 && frame.All(t => t.dtype == ScalarType.Int32 && t.shape is [1] && t.item<int>() == 0))
                {
                    source.ExpectEnd();
                    return EmptyImage();
                }
                Process(frame[0], HybridVisionGrid.Read(frame[1]));
            }
        }
        if (count == 0 || !partial && next != count)
            throw new InvalidDataException("Incomplete video sequence.");
        return (projected?.narrow(0, 0, offset), spans.ToArray());

        (Tensor?, MediaSpan[]) EmptyImage()
        {
            if (!OptionalImage.Legacy(stage))
                throw new InvalidDataException("A bound image is missing from this stage.");
            if (output != null) OptionalImage.WriteEmpty(output);
            return (null, []);
        }

        void Process(Tensor frame, HybridVisionGrid grid)
        {
            using var scope = NewDisposeScope();
            grid.Validate();
            if (grid.TileRows != 0 || (grid.Tenths >= 0) != video || grid.Tenths < timestamp ||
                grid.Rows > gridRows || grid.Height % tower.MergeSize != 0 || grid.Width % tower.MergeSize != 0 ||
                grid.Count > maximum || count != 0 && count != grid.Count || next >= 0 && grid.Index != next)
                throw new InvalidDataException("Invalid temporal patch layout or video timestamp.");
            timestamp = grid.Tenths;
            count = grid.Count;
            next = grid.Index + 1;
            var value = stage.First ? encoder.Embed(frame, grid) : frame;
            if (stage.Start < model.Embedding)
            {
                value = encoder.Encode(value, grid);
                if (stage.Runs(model.Embedding - 1)) value = decoder.NormalizeEmbedding(value);
            }
            if (output != null)
            {
                output.Write(value, grid.Pack());
                return;
            }
            int rows = grid.Rows / tower.MergeSize / tower.MergeSize;
            if (value.dtype != ScalarType.Float32 || value.shape is not [var n, var channels] ||
                n != rows || channels != hidden || rows > capacity - offset)
                throw new InvalidDataException("Invalid projected media dimensions.");
            projected!.narrow(0, offset, rows).copy_(value);
            spans.Add(new(rows, timestamp, Height: grid.Height, Width: grid.Width));
            offset += rows;
        }
    }

    private int VideoFrames => Math.Min(stage.Limits.MaxVideoFrames, stage.Limits.VideoFramesPerPrompt);
}
