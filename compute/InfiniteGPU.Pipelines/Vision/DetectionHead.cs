using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Independent class and centre/extent predictions for each object query.
/// The background logit participates in softmax but is never reported as a detection.</summary>
internal static class DetectionHead
{
    private sealed record Box(int xmin, int ymin, int xmax, int ymax);
    private sealed record Detection(float score, string label, Box box);

    internal static (Tensor Logits, Tensor Boxes) Predict(ModelWeights weights, Tensor hidden, int classLayers, int boxLayers)
    {
        using var scope = NewDisposeScope();
        var scores = classLayers == 0 ? weights.Linear(hidden, "class_labels_classifier") :
            Project("class_labels_classifier.layers.", classLayers);
        var boxes = Project("bbox_predictor.layers.", boxLayers).sigmoid_();
        return (scores.MoveToOuterDisposeScope(), boxes.MoveToOuterDisposeScope());

        Tensor Project(string root, int depth)
        {
            var current = hidden;
            for (int i = 0; i < depth; ++i)
            {
                var next = weights.Linear(current, root + i);
                if (i > 0) current.Dispose();
                if (i + 1 < depth) next.relu_();
                current = next;
            }
            return current;
        }
    }

    internal static PipelineReply Report(StageContext stage, Dictionary<int, string>? labels, int width, int height,
        Tensor logits, Tensor boxes)
    {
        if (width < 1 || height < 1 || (long)width * height > stage.Limits.MaxImagePixels ||
            logits.shape is not [1, > 0, > 1] || !boxes.shape.AsSpan().SequenceEqual([1L, logits.size(1), 4]))
            throw new InvalidDataException("Invalid detection output.");
        using var scope = NewDisposeScope();
        var locations = Neural.Floats(boxes);
        int classes = checked((int)logits.size(2));
        var scores = Neural.Floats(logits.softmax(-1));
        var result = new List<Detection>();
        for (int i = 0; i < locations.Length; i += 4)
        {
            var row = scores.AsSpan(i / 4 * classes, classes - 1);
            int best = 0;
            for (int j = 1; j < row.Length; ++j) if (row[j] > row[best]) best = j;
            if (!float.IsFinite(row[best])) throw new InvalidDataException("Invalid detection score.");
            if (row[best] <= stage.Limits.DetectionScoreThreshold) continue;
            float x = locations[i] * width, y = locations[i + 1] * height;
            float dx = locations[i + 2] * width / 2, dy = locations[i + 3] * height / 2;
            result.Add(new(row[best], labels?.GetValueOrDefault(best) ?? $"LABEL_{best}",
                new(checked((int)(x - dx)), checked((int)(y - dy)), checked((int)(x + dx)), checked((int)(y + dy)))));
        }
        return PipelineReply.Data(result.OrderByDescending(item => item.score));
    }
}
