using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    private sealed record Feature(long[] Shape, float[] Values)
    {
        internal static Feature Of(Tensor value) => new(value.shape, Neural.Floats(value));

        internal float Compare(JsonElement output)
        {
            int index = 0;
            float error = 0;
            Visit(output, 0);
            Require(index == Values.Length && error < 1e-5f, $"Image features differ from dense reference by {error:E4}.");
            return error;

            void Visit(JsonElement element, int axis)
            {
                if (axis < Shape.Length)
                {
                    Require(element.GetArrayLength() == Shape[axis], $"Invalid feature shape on axis {axis}.");
                    foreach (var child in element.EnumerateArray()) Visit(child, axis + 1);
                    return;
                }
                error = Math.Max(error, Math.Abs(Values[index++] - element.GetSingle()));
            }
        }
    }

    private sealed record Expected(Feature[] Maps, bool Backbone, Feature[]? Classes = null, ScoredLabel[]? Labels = null,
        byte[]? Raster = null)
    {
        internal float Compare(PipelineReply reply, string? directory = null)
        {
            if (Raster != null)
            {
                Require(reply.Format == "png" && directory != null &&
                    Raster.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(directory, "result.bin"))),
                    "The segmentation mask differs from the dense reference.");
                return 0;
            }
            var json = reply.Json ?? throw new InvalidDataException("Missing image features.");
            if (Labels != null)
            {
                Require(json.GetArrayLength() == Labels.Length, "Missing image label.");
                float maximum = 0;
                for (int i = 0; i < Labels.Length; i++)
                {
                    Require(json[i].GetProperty("label").GetString() == Labels[i].Label, "Incorrect label rank.");
                    maximum = Math.Max(maximum, Math.Abs(json[i].GetProperty("score").GetSingle() - Labels[i].Score));
                }
                Require(maximum < 1e-5f, $"Unexpected image scores {maximum:E4}.");
                return maximum;
            }
            if (!Backbone) return Maps.Single().Compare(json);
            var levels = json.GetProperty("feature_maps");
            Require(levels.GetArrayLength() == Maps.Length, "Invalid pyramid size.");
            float error = levels.EnumerateArray().Select((m, n) => Maps[n].Compare(m)).Max();
            bool present = json.TryGetProperty("cls_tokens", out var classes);
            Require(present == (Classes != null), "Unexpected class tokens.");
            if (Classes == null) return error;
            Require(classes.GetArrayLength() == Classes.Length, "Missing class tokens.");
            return Math.Max(error, classes.EnumerateArray().Select((m, n) => Classes[n].Compare(m)).Max());
        }
    }

    // Use a full score matrix, unmerged projections and an independent trigonometric table.
    // The additional prefix rows receive zero phase instead of being omitted from rotation.
    private static Expected Patches(StageContext context, AxialImageGeometry model)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var config = Configuration.Read<AxialImageConfiguration>(context.Model);
        var weights = context.Weights;
        string stem = model.Root + "embeddings.";
        var pixels = new ImageProcessor(context).Load(model.Width, targetHeight: model.Height);
        var x = ImageTokens(weights, model, pixels, stem);
        int head = model.Channels / model.Heads;
        var angles = new float[model.Tokens * head];
        for (int p = 0; model.Rotary && p < model.Patches; p++)
        for (int channel = 0; channel < head; channel++)
        {
            bool vertical = channel % (head / 2) < head / 4;
            int index = vertical ? p / model.Columns : p % model.Columns;
            int length = vertical ? model.Rows : model.Columns;
            double unit = (2d * index + 1) / length - 1;
            double period = Math.Pow(model.Theta, (channel % (head / 4)) * 4d / head);
            angles[(p + model.Prefix) * head + channel] = (float)(Math.Tau * unit / period);
        }
        var frequency = tensor(angles).view(model.Tokens, head);
        var cosines = frequency.cos();
        var sines = frequency.sin();
        var maps = new List<Feature>();
        var classes = new List<Feature>();
        for (int i = 0; i <= model.Levels[^1]; i++)
        {
            if (model.Levels.Contains(i))
            {
                var y = model.Normalize || model.Rotary && i == model.Layers ?
                    weights.Norm(x, model.Root + (model.Rotary ? "norm" : "layernorm"), config.LayerNormEps) : x;
                if (context.Task == "image-classification") return Scores(weights, config, model, y);
                if (!model.Backbone) return new([Feature.Of(y.squeeze(0))], false);
                if (model.ClassTokens) classes.Add(Feature.Of(y.select(1, 0).squeeze(0)));
                var image = !model.Rotary && !model.Reshape ? y.squeeze(0) : y.narrow(1, model.Prefix, model.Patches).squeeze(0);
                if (model.Reshape) image = image.view(model.Rows, model.Columns, model.Channels).permute(2, 0, 1);
                maps.Add(Feature.Of(image));
            }
            if (i == model.Levels[^1]) break;
            string layer = model.Stack + i + ".";
            string attention = layer + "attention.";
            var norm = weights.Norm(x, layer + "norm1", config.LayerNormEps);
            bool nested = weights.Has(attention + "attention.query.weight");
            Tensor Project(string role, string name) => weights.Linear(norm, attention + (nested ? "attention." + name : role + "_proj"))
                .view(model.Tokens, model.Heads, head).transpose(0, 1);
            Tensor Rotate(Tensor state)
            {
                if (!model.Rotary) return state;
                var halves = state.chunk(2, -1);
                return state * cosines + cat([-halves[1], halves[0]], -1) * sines;
            }
            var scores = Rotate(Project("q", "query")).matmul(Rotate(Project("k", "key")).transpose(1, 2)) / Math.Sqrt(head);
            var output = scores.softmax(-1).matmul(Project("v", "value")).transpose(0, 1).reshape(1, model.Tokens, model.Channels);
            var residual = x + weights.Linear(output, attention + (nested ? "output.dense" : "o_proj")) *
                weights[layer + "layer_scale1.lambda1"];
            var normalized = weights.Norm(residual, layer + "norm2", config.LayerNormEps);
            var projected = Expansion(weights, model, normalized, layer + "mlp.", config.HiddenAct);
            x = residual + projected * weights[layer + "layer_scale2.lambda1"];
        }
        return new(maps.ToArray(), true, model.ClassTokens ? classes.ToArray() : null);
    }
}
