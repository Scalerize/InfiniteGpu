using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    private static Expected AbsolutePatches(StageContext stage, PatchImageGeometry model)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var config = Configuration.Read<VisionConfiguration>(stage.Model);
        var weights = stage.Weights;
        var stack = model.Stack ?? throw new InvalidDataException("Expected an absolute patch stack.");
        var pixels = new ImageProcessor(stage, config.ImageSettings).Load(model.ImageSize, targetHeight: model.Height);
        string stem = model.Root + "embeddings.";
        string projection = stem + "patch_embeddings.projection";
        var map = nn.functional.conv2d(pixels, weights[projection + ".weight"], weights.Optional(projection + ".bias"),
            [stack.PatchHeight, model.Patch]);
        var patches = map.flatten(2).transpose(1, 2);
        var cls = weights[stem + "cls_token"];
        var x = weights.Optional(stem + "distillation_token") is { } extra ? cat([cls, extra, patches], 1)
            : cat([cls, patches], 1);
        x.add_(weights[stem + "position_embeddings"]);
        int width = model.Width / model.Heads;
        for (int i = 0; i < model.Layers; ++i)
        {
            string path = $"{model.Root}{stack.Path}{i}.";
            bool direct = weights.Has(path + "attention.q_proj.weight");
            var before = weights.Norm(x, path + "layernorm_before", config.LayerNormEps);
            Tensor Project(string oldName, string newName) => weights.Linear(before, path + "attention." +
                (direct ? newName + "_proj" : "attention." + oldName)).view(model.Tokens, model.Heads, width).transpose(0, 1);
            var scores = Project("query", "q").matmul(Project("key", "k").transpose(1, 2)) / Math.Sqrt(width);
            var attended = scores.softmax(-1).matmul(Project("value", "v")).transpose(0, 1).reshape(1, model.Tokens, model.Width);
            x = x + weights.Linear(attended, path + (direct ? "attention.o_proj" : "attention.output.dense"));
            var after = weights.Norm(x, path + "layernorm_after", config.LayerNormEps);
            var hidden = Neural.Activate(weights.Linear(after, path + (direct ? "mlp.fc1" : "intermediate.dense")),
                config.HiddenAct);
            x = x + weights.Linear(hidden, path + (direct ? "mlp.fc2" : "output.dense"));
        }
        x = weights.Norm(x, model.Root + "layernorm", config.LayerNormEps);
        if (stage.Task == "image-feature-extraction") return new([Feature.Of(x.squeeze(0))], false);
        var logits = weights.Has("classifier.weight") ? weights.Linear(x.select(1, 0), "classifier") :
            (weights.Linear(x.select(1, 0), "cls_classifier") + weights.Linear(x.select(1, 1), "distillation_classifier")) * .5;
        return Scores(logits, config.Labels);
    }

    // Rewrite only tensor names. Every payload byte comes from the original public fixture.
    private static string DirectProjections(string snapshot, DirectoryInfo destination)
    {
        var archive = new SafeTensorArchive(snapshot);
        var coefficients = archive.Tensors.Select(t => t with { Name = Direct(t.Name) }).ToArray();
        LocalCheckpoint.Write(destination.FullName, coefficients);
        foreach (var name in new[] { "config.json", "preprocessor_config.json" })
            File.Copy(Path.Combine(snapshot, name), Path.Combine(destination.FullName, name));
        return destination.FullName;

        static string Direct(string name) => name
            .Replace("encoder.layer.", "layers.", StringComparison.Ordinal)
            .Replace("attention.attention.query.", "attention.q_proj.", StringComparison.Ordinal)
            .Replace("attention.attention.key.", "attention.k_proj.", StringComparison.Ordinal)
            .Replace("attention.attention.value.", "attention.v_proj.", StringComparison.Ordinal)
            .Replace("attention.output.dense.", "attention.o_proj.", StringComparison.Ordinal)
            .Replace("intermediate.dense.", "mlp.fc1.", StringComparison.Ordinal)
            .Replace("output.dense.", "mlp.fc2.", StringComparison.Ordinal);
    }
}
