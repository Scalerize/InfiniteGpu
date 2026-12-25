using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using SkiaSharp;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    private static Expected MaskReference(StageContext context, ContextMaskGeometry shape, Tensor map, float[]? published)
    {
        using var scope = NewDisposeScope();
        const string prefix = "mobile.mask.";
        var weights = context.Weights;
        Tensor Branch(Tensor input, string name)
        {
            string key = prefix + name + ".";
            string norm = key + "normalization.";
            var projected = nn.functional.conv2d(input, weights[key + "convolution.weight"], weights.Optional(key + "convolution.bias"));
            Tensor Scale(string role) => weights[norm + role].view(1, -1, 1, 1);
            var normalized = (projected - Scale("running_mean")) / (Scale("running_var") + 1e-5).sqrt();
            return (normalized * Scale("weight") + Scale("bias")).relu();
        }

        // The reference allocates the concatenated spatial grid and applies the complete
        // projection. It is independent of the worker's constant-vector reduction.
        var global = Branch(nn.functional.adaptive_avg_pool2d(map, [1L, 1L]), "conv_pool");
        var local = Branch(map, "conv_aspp");
        var features = cat([global.expand(1, shape.Global, map.size(2), map.size(3)), local], 1);
        var merged = Branch(features, "conv_projection");
        const string classifier = prefix + "classifier.convolution";
        var logits = nn.functional.conv2d(merged, weights[classifier + ".weight"], weights.Optional(classifier + ".bias"));
        var actual = new ContextMask(context, shape, weights).Logits(map);
        var error = (actual - logits).abs().max().item<float>();
        Require(error <= 2e-4f, $"Grouped mask projection changed logits by {error:E5}.");
        Console.WriteLine($"PASS context merge, shape {string.Join('x', logits.shape)}, max difference {error:E5}.");
        if (published != null)
        {
            var values = Neural.Floats(logits.narrow(1, 0, 3).narrow(2, 0, 3).narrow(3, 0, 3));
            Console.WriteLine("Segmentation sample " + System.Text.Json.JsonSerializer.Serialize(values));
            Require(published.Length == values.Length, "Expected 3 channels of size 3x3.");
            float delta = published.Zip(values, (a, b) => Math.Abs(a - b)).Max();
            Require(delta < 2e-4f, $"Unexpected segmentation values, max difference {delta:E5}.");
            Console.WriteLine($"PASS published mask logits, max difference {delta:E5}.");
        }
        using var file = File.OpenRead(Path.Combine(context.Directory, "input.image"));
        using var image = SKCodec.Create(file);
        string directory = Directory.CreateDirectory(Path.Combine(context.Directory, "dense-mask")).FullName;
        var target = context with { Directory = directory };
        SemanticMask.Render(target, logits, image.Info.Height, image.Info.Width);
        return new([], false, Raster: File.ReadAllBytes(target.OutputPath));
    }
}
