using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    // Independent eager reference. Padding uses the explicit output formula, normalization
    // uses the stored statistics and the inner gate is evaluated on plain feature vectors.
    private static Expected Mobile(StageContext context, MobileImageGeometry model, float[]? expected)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var config = Configuration.Read<MobileImageConfiguration>(context.Model);
        var weights = context.Weights;

        Tensor Conv(Tensor input, string name, string? norm, int stride = 1, MobileUnit? unit = null)
        {
            using var op = NewDisposeScope();
            var filter = weights[name + ".weight"];
            long dilation = unit?.Dilation ?? 1;
            long side = 1 + (filter.size(-1) - 1) * dilation;
            long Pad(long n) => (unit?.Padding ?? model.Padding) switch
            {
                ImagePadding.Same => Math.Max(0, ((n + stride - 1) / stride - 1) * stride + side - n),
                ImagePadding.EndBiased when stride > 1 => side - 2,
                _ => side - 1
            };
            long h = Pad(input.size(2)), w = Pad(input.size(3));
            var padded = nn.functional.pad(input, new long[] { w / 2, (w + 1) / 2, h / 2, (h + 1) / 2 });
            int groups = checked((int)(input.size(1) / filter.size(1)));
            var y = nn.functional.conv2d(padded, filter, weights.Optional(name + ".bias"), [stride, stride],
                dilation: [dilation, dilation], groups: groups);
            if (norm == null) return y.MoveToOuterDisposeScope();
            Tensor Channel(string field) => weights[norm + "." + field].view(1, -1, 1, 1);
            var scaled = (y - Channel("running_mean")) / (Channel("running_var") + model.Epsilon).sqrt();
            return (scaled * Channel("weight") + Channel("bias")).MoveToOuterDisposeScope();
        }
        static Tensor Activate(Tensor x, MobileActivation kind) => kind switch
        {
            MobileActivation.Silu => x * x.sigmoid(),
            MobileActivation.Relu => x.relu(),
            MobileActivation.Relu6 => x.relu().clamp_max(6),
            MobileActivation.HardSwish => x * (x / 6 + .5).clamp(0, 1),
            _ => throw new InvalidDataException()
        };
        var pixels = new ImageProcessor(context, config.ImageSettings).Load(model.Width, targetHeight: model.Height);
        var x = Activate(Conv(pixels, "mobile.stem.conv", "mobile.stem.norm", 2), model.Activation);
        foreach (var unit in model.Units)
        {
            using var block = NewDisposeScope();
            string p = unit.Prefix;
            bool expansion = weights.Has(p + "bn3.weight");
            Tensor y = x;
            if (expansion) y = Activate(Conv(y, p + "conv_pw", p + "bn1"), unit.Activation);
            string spatial = weights.Has(p + "conv_dw.weight") ? "conv_dw" : weights.Has(p + "conv.weight") ? "conv" : "conv_exp";
            y = Activate(Conv(y, p + spatial, p + (expansion ? "bn2" : "bn1"), unit.Stride, unit), unit.Activation);
            if (weights.Has(p + "se.conv_reduce.weight"))
            {
                Tensor Linear(Tensor t, string op)
                {
                    string name = p + "se." + op;
                    return nn.functional.linear(t, weights[name + ".weight"].flatten(1), weights.Optional(name + ".bias"));
                }
                var squeezed = Linear(y.flatten(2).mean([2]), "conv_reduce");
                var gate = Linear(model.HardGate ? squeezed.relu() : Activate(squeezed, unit.Activation), "conv_expand");
                y = y * (model.HardGate ? (gate / 6 + .5).clamp(0, 1) : gate.sigmoid()).view(1, -1, 1, 1);
            }
            if (spatial != "conv")
                y = Conv(y, p + (weights.Has(p + "conv_pwl.weight") ? "conv_pwl" : "conv_pw"), p + (expansion ? "bn3" : "bn2"));
            if (unit.Residual) y = x + y;
            x.Dispose();
            x = y.MoveToOuterDisposeScope();
        }
        if (model.Mask != null) return MaskReference(context, model.Mask, x, expected);
        if (context.Task == "image-classification" || !model.PoolFirst)
        {
            if (model.PoolFirst) x = nn.functional.adaptive_avg_pool2d(x, [1L, 1L]);
            x = Activate(Conv(x, "mobile.head.conv", model.PoolFirst ? null : "mobile.head.norm"), model.Activation);
        }
        if (context.Task == "image-feature-extraction") return new([Feature.Of(x.flatten(2).transpose(1, 2).squeeze(0))], false);
        var logits = weights.Linear(x.mean([2, 3]), "mobile.head.classifier");
        if (expected != null)
        {
            var actual = Neural.Floats(logits).Take(expected.Length).ToArray();
            Console.WriteLine("Mobile logits " + System.Text.Json.JsonSerializer.Serialize(actual));
            Require(actual.Length == expected.Length, "Missing reference logits.");
            float error = expected.Zip(actual, (a, b) => Math.Abs(a - b)).Max();
            Require(error <= 2e-4f, $"Unexpected published logits, max difference {error:E5}.");
            Console.WriteLine($"PASS published logits, max difference {error:E5}.");
        }
        return Scores(logits, config.Labels);
    }
}
