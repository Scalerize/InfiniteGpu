using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record PyramidConfiguration(string TensorRoot, bool GroupedStages, int[] Depths, int[] HiddenSizes,
    int[] Strides, int[] SrRatios, int[] NumAttentionHeads, string HiddenAct = "gelu",
    [property: JsonPropertyName("id2label")] Dictionary<int, string>? Labels = null);

/// <summary>Carry a single map across layers and preserve completed levels only for the dense prediction head.</summary>
internal sealed class PyramidEncoder(StageContext stage, PyramidConfiguration config)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly PyramidNames _names = new(config.TensorRoot, config.GroupedStages);
    private bool Dense => stage.Task == "image-segmentation";

    internal PipelineReply Run()
    {
        int layers = checked(config.Depths.Length + config.Depths.Sum());
        stage.OutputBlock(checked(layers + 1), layers);
        var settings = Configuration.ReadOrDefault<ImageSettings>(stage.Model, "preprocessor_config.json");
        int width = settings.Dimension("width", 512), height = settings.Dimension("height", width);
        if (width <= 0 || height <= 0 || Math.Max(width, height) > stage.Limits.MaxImageSide ||
            (long)height * width > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid pyramid input dimensions.");
        Tensor size, state;
        var features = new List<Tensor>();
        if (stage.First)
        {
            var processor = new ImageProcessor(stage, settings);
            state = processor.Load(width, targetHeight: height);
            size = tensor(new[] { processor.OriginalHeight, processor.OriginalWidth });
        }
        else
        {
            var frame = Resume(height, width);
            (size, state) = (frame[0], frame[^1]);
            features.AddRange(frame.AsSpan(1, frame.Length - 2));
        }
        if (size.dtype != ScalarType.Int32 || !size.shape.AsSpan().SequenceEqual([2L]))
            throw new InvalidDataException("Invalid input image dimensions.");
        var dimensions = MemoryMarshal.Cast<byte, int>(size.bytes);
        int targetH = dimensions[0], targetW = dimensions[1];
        if (targetH <= 0 || targetW <= 0 || (long)targetW * targetH > stage.Limits.SourcePixels)
            throw new InvalidDataException("Invalid image mask dimensions.");

        int index = 0;
        for (int i = 0; i < config.Depths.Length; i++)
        {
            if (stage.Runs(index))
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                var next = Embed(state, i);
                if (Dense && i > 0) features.Add(state);
                else state.Dispose();
                state = next;
            }
            index++;
            for (int j = 0; j < config.Depths[i]; j++, index++)
            {
                if (!stage.Runs(index)) continue;
                stage.Cancellation.ThrowIfCancellationRequested();
                var next = Block(state, i, j);
                state.Dispose();
                state = next;
            }
            if (index >= stage.End) break;
        }
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            output.Write([size, .. features, state]);
            return new(Format: "igpa");
        }
        if (Dense)
        {
            features.Add(state);
            return new SemanticMask(stage, _names).Decode(features, targetH, targetW);
        }
        if (stage.Task == "image-feature-extraction")
            return FeatureMatrixOutput.Write(stage, Tokens(state));
        // Transfers store contiguous NCHW. Reduce in that same order when the
        // last attention layer and the classifier share a worker.
        var scores = _weights.Linear(state.contiguous().mean([2, 3]), "classifier").softmax(-1);
        return Classification.Top(Neural.Floats(scores), config.Labels);
    }

    private Tensor[] Resume(int height, int width)
    {
        int previous = 0, offset = 0;
        foreach (var depth in config.Depths)
        {
            if (offset >= stage.Start) break;
            previous++;
            offset = checked(offset + depth + 1);
        }
        if (previous == 0) throw new InvalidDataException("Missing pyramid stage.");
        var shapes = new ImageFeatureShape[Dense ? previous : 1];
        var limits = new ActivationLimit[checked(shapes.Length + 1)];
        limits[0] = ActivationLimit.Integers(2);
        for (int i = 0; i < previous; i++)
        {
            int stride = config.Strides[i];
            if (stride <= 0) throw new InvalidDataException("Invalid pyramid stride.");
            height = (height - 1) / stride + 1;
            width = (width - 1) / stride + 1;
            if (!Dense && i < previous - 1) continue;
            int index = Dense ? i : 0;
            shapes[index] = new(height, width, config.HiddenSizes[i]);
            limits[index + 1] = ActivationLimit.Floats(4, shapes[index].Rows, shapes[index].Channels);
        }
        using var input = new ActivationStream(stage, false);
        var frame = input.ReadBounded(limits);
        input.ExpectEnd();
        var maps = new ImageFeatureBuffer(stage, channelsLast: false);
        for (int i = 0; i < shapes.Length; ++i) maps.Validate(frame[i + 1], shapes[i]);
        return frame;
    }

    private static Tensor Tokens(Tensor x) => x.flatten(2).transpose(1, 2);
    private static Tensor Raster(Tensor x, Tensor like) => x.transpose(1, 2).reshape(1, -1, like.size(2), like.size(3));

    private Tensor Conv(Tensor input, string name, int stride, bool pad, long groups = 1)
    {
        var kernel = _weights[name + ".weight"];
        long margin = pad ? kernel.size(-1) / 2 : 0;
        return nn.functional.conv2d(input, kernel, _weights.Optional(name + ".bias"),
            [stride, stride], [margin, margin], groups: groups);
    }

    private Tensor Embed(Tensor x, int level)
    {
        using var scope = NewDisposeScope();
        string path = _names.Patch(level);
        var map = Conv(x, path + ".proj", config.Strides[level], true);
        return Raster(_weights.Norm(Tokens(map), path + ".layer_norm", 1e-5), map).MoveToOuterDisposeScope();
    }

    private Tensor Attend(Tensor x, Tensor map, string path, int level)
    {
        using var scope = NewDisposeScope();
        var query = _weights.Norm(x, path + _names.FirstNorm, 1e-5);
        var context = query;
        if (config.SrRatios[level] > 1)
        {
            var reduced = Conv(Raster(query, map), path + _names.Shrink, config.SrRatios[level], false);
            context = _weights.Norm(Tokens(reduced), path + _names.ShrinkNorm, 1e-5);
        }
        var (q, k, v) = _weights.Branches(query, context, path + _names.Query, path + _names.Key, path + _names.Value);
        var result = Neural.AttentionRows(q, k, v, config.NumAttentionHeads[level],
            stage.Limits.PrefillChunkTokens, stage.Cancellation);
        return (x + _weights.Linear(result, path + _names.Output)).MoveToOuterDisposeScope();
    }

    private Tensor Block(Tensor map, int level, int index)
    {
        using var scope = NewDisposeScope();
        string path = _names.Layer(level) + index;
        var skip = Attend(Tokens(map), map, path, level);
        var x = _weights.Linear(_weights.Norm(skip, path + _names.SecondNorm, 1e-5), path + _names.Expand);
        var channels = Conv(Raster(x, map), path + PyramidNames.Spatial, 1, true, x.size(-1));
        var state = skip + _weights.Linear(Neural.Activate(Tokens(channels), config.HiddenAct), path + _names.Reduce);
        if (index + 1 == config.Depths[level]) state = _weights.Norm(state, _names.Norm(level), 1e-5);
        return Raster(state, map).MoveToOuterDisposeScope();
    }
}
