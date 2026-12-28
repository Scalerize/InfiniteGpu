using System.Runtime.InteropServices;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DerivativeChecks
{
    internal static void Run(IFxExecutor runtime)
    {
        int count = 0;
        FxRegion labels = new(0, 2, [new(FxOp.Aten, 0,
            Call: new("soft_margin_loss", "", [0, 1], new()))], [2]);
        if (!FxGradients.FrozenTargets(labels, i => i == 0).SetEquals([1]))
            throw new InvalidDataException("Soft margin labels were not frozen.");
        Reject(labels, true);
        Reject(new(0, 1, [new(FxOp.Aten, 0, Call: new("soft_margin_loss", "", [0, 0], new()))], [1]), false);
        Reject(new(0, 1, [new(FxOp.Neg, 0), .. labels.Steps], [2]), false);
        static void Reject(FxRegion region, bool trainable)
        {
            try { _ = FxGradients.FrozenTargets(region, _ => trainable); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("An invalid soft margin target was accepted.");
        }

        var x = Tensor([2, 2], [.22f, .43f, .51f, .64f]);
        var weights = Tensor([3, 2], [.2f, .4f, .5f, .3f, .1f, -.3f]);
        var bias = Tensor([3], [.2f, .1f, -.2f]);
        foreach (bool batchFirst in new[] { true, false })
        foreach (bool left in new[] { true, false })
            Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("pad_sequence", "", [0, 1, 1],
                new(new AtenFlag("batch_first", batchFirst), new AtenText("padding_side", left ? "left" : "right"))))],
                [2]), x, Tensor([1, 2], [.25f, -.4f]));
        foreach (bool full in new[] { false, true })
        {
            var args = new AtenArguments(new AtenIntegers("normalized_shape", full ? [2, 2] : [2]),
                new AtenNumber("eps", .125));
            var scale = full ? Tensor([2, 2], [-.3f, .6f, .4f, -.2f]) : Tensor([2], [.76f, .35f]);
            var offset = full ? Tensor([2, 2], [1, -.3f, 0, .7f]) : Tensor([2], [-.6f, .42f]);
            Check(new(0, 3, [new(FxOp.Aten, 0, Call: new("layer_norm", "", [0, 1, 2], args))], [3]),
                x, scale, offset);
            Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("rms_norm", "", [0, 1], args))], [2]), x, scale);
            foreach (string bare in new[] { "layer_norm", "rms_norm" })
                Check(new(0, 1, [new(FxOp.Aten, 0, Call: new(bare, "", [0], args))], [1]), x);
        }
        // A non-square linear layer with two consumers of its output and a broadcast bias.
        Check(new(0, 3, [new(FxOp.Transpose2D, 1), new(FxOp.MatMul, 0, 3), new(FxOp.Add, 4, 2),
            new(FxOp.Softmax, 5, Scalar: -1), new(FxOp.LogSoftmax, 5, Scalar: 0)], [6, 7]), x, weights, bias);
        foreach (var op in new[] { FxOp.Sin, FxOp.Cos, FxOp.Square, FxOp.Neg, FxOp.Sum, FxOp.Mean,
            FxOp.Tanh, FxOp.Sigmoid, FxOp.Exp, FxOp.Log, FxOp.Sqrt, FxOp.Reciprocal, FxOp.Tan, FxOp.Sinh,
            FxOp.Cosh, FxOp.Asin, FxOp.Acos, FxOp.Atan, FxOp.Asinh, FxOp.Atanh, FxOp.Erf })
            Check(new(0, 1, [new(op, 0)], [1]), x);
        Check(new(0, 1, [new(FxOp.Acosh, 0)], [1]), Tensor([2], [1.4f, 2.2f]));
        foreach (var op in new[] { FxOp.Add, FxOp.Subtract, FxOp.Divide, FxOp.Power, FxOp.Multiply })
        {
            Check(new(0, 2, [new(op, 0, 1)], [2]), x, Tensor([2], [.51f, .79f]));
            Check(new(0, 1, [new(op, 0, Scalar: 1.4f)], [1]), x);
        }
        Check(new(0, 1, [new(FxOp.Power, 0, Scalar: 0)], [1]), Tensor([2], [0, 1]));
        var slopes = Tensor([2, 4], [-4.25f, -1.32f, -.62f, -.33f, .29f, .71f, 1.73f, 7.5f]);
        Check(new(0, 1, [new(FxOp.Relu, 0), new(FxOp.Abs, 0)], [1, 2]), slopes);
        foreach (string name in new[] { "relu", "relu6", "leaky_relu", "hardtanh", "hardswish", "hardsigmoid",
            "elu", "silu", "gelu", "softplus", "mish", "softshrink", "hardshrink", "abs", "absolute" })
            CheckActivation(name);
        CheckActivation("leaky_relu", new AtenNumber("negative_slope", -.2));
        CheckActivation("gelu", new AtenText("approximate", "tanh"));
        CheckActivation("elu", new AtenNumber("alpha", .76));
        CheckActivation("hardtanh", new AtenNumber("min_val", -.5), new AtenNumber("max_val", .5));
        CheckActivation("threshold", new AtenNumber("threshold", .5), new AtenNumber("value", -2));
        CheckActivation("glu");
        CheckActivation("glu", new AtenInteger("dim", 0));

        void CheckActivation(string name, params AtenArgument[] args)
        {
            // The input to the activation follows a dead saved value. Compact must
            // renumber every dependency in the backward ATen call, including the seed.
            Check(new(0, 1, [new(FxOp.Neg, 0), new(FxOp.Aten, 1, Call: new(name, "", [1], new(args))),
                new(FxOp.Multiply, 2, Scalar: -.25f)], [3]), slopes);
        }

        foreach (string loss in new[] { "l1_loss", "mse_loss", "smooth_l1_loss", "huber_loss",
            "binary_cross_entropy_with_logits", "soft_margin_loss" })
        foreach (int mode in new[] { 0, 1, 2 })
        {
            var reduction = new AtenInteger("reduction", mode);
            var args = loss switch
            {
                "huber_loss" => new AtenArguments(reduction, new AtenNumber("delta", .25)),
                "smooth_l1_loss" => new AtenArguments(reduction, new AtenNumber("beta", .25)),
                _ => new AtenArguments(reduction)
            };
            Check(new(0, 2, [new(FxOp.Aten, 0, Call: new(loss, "", [0, 1], args))], [2]),
                x, Tensor([2, 2], [-.2f, .5f, .75f, .33f]));
        }
        foreach (int axis in new[] { -1, 0 })
        {
            var lengths = new AtenArguments(new AtenInteger("dimension", axis),
                new AtenInteger("size", 2), new AtenInteger("step", 1));
            Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("unfold_copy", "", [0], lengths))], [1]), slopes);
        }
        AtenArgument[] window = [new AtenIntegers("kernel_size", [2, 2]), new AtenIntegers("dilation", [1, 1]),
            new AtenIntegers("padding", [0, 0]), new AtenIntegers("stride", [1, 1])];
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("im2col", "", [0], new(window)))], [1]),
            Tensor([1, 1, 3, 3], [.2f, .3f, .5f, -.3f, .1f, 0, .8f, -.3f, .7f]));
        var reconstruction = new AtenArguments([.. window, new AtenIntegers("output_size", [3, 3])]);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("col2im", "", [0], reconstruction))], [1]),
            Tensor([1, 4, 4], Enumerable.Range(1, 16).Select(i => i * .025f).ToArray()));
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("reflection_pad1d", "", [0],
            new(new AtenIntegers("padding", [1, 1]))))], [1]), x);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("pad", "", [0],
            new(new AtenIntegers("pad", [3, 2]), new AtenText("mode", "replicate"))))], [1]), weights);
        var image = Tensor([1, 1, 2, 2], [.4f, -.3f, .25f, -.125f]);
        var doubleSize = new AtenIntegers("output_size", [4, 4]);
        foreach (var name in new[] { "upsample_nearest2d", "_upsample_nearest_exact2d" })
            Check(new(0, 1, [new(FxOp.Aten, 0, Call: new(name, "", [0], new(doubleSize)))], [1]), image);
        var linear = new FxStep(FxOp.Aten, 0, Call: new("upsample_bilinear2d", "", [0],
            new(doubleSize, new AtenFlag("align_corners", false))));
        Check(new(0, 1, [linear], [1]), image);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("upsample_bilinear2d", "", [0],
            new(new AtenIntegers("output_size", [3, 3]), new AtenFlag("align_corners", true))))], [1]), image);
        var pool = new AtenArguments(new AtenIntegers("kernel_size", [2, 2]));
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("avg_pool2d", "", [0], pool))], [1]), image);
        // Keep one axis unchanged so the composed reverse pass fits the
        // one-KiB contract fixture with both operators' workspaces charged.
        var wide = new FxStep(FxOp.Aten, 0, Call: new("upsample_bilinear2d", "", [0],
            new(new AtenIntegers("output_size", [2, 4]), new AtenFlag("align_corners", false))));
        Check(new(0, 1, [wide, new(FxOp.Aten, 1, Call: new("avg_pool2d", "", [1], pool))], [2]), image);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("adaptive_avg_pool2d", "", [0],
            new(new AtenIntegers("output_size", [1, 1]))))], [1]), image);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("_safe_softmax", "", [0],
            new(new AtenInteger("dim", -1))))], [1]), x);
        Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("_masked_softmax", "", [0, 1],
            new(new AtenInteger("dim", -1), new AtenInteger("mask_type", 2))))], [2]),
            x, new(FxElementType.Bool, [2, 2], [0, 1, 0, 0]));
        // The unweighted lookup follows the usual mathematical gradient. Padding and
        // frequency scaling have PyTorch-specific rules checked against native autograd.
        var ids = MemoryMarshal.AsBytes(new long[] { 1, 0, 1, 1 }.AsSpan()).ToArray();
        var indices = new FxTensor(FxElementType.Int64, [2, 2], ids);
        Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("embedding", "", [0, 1], new()))], [2]), x, indices);
        foreach (string op in new[] { "gather", "take_along_dim", "index_select" })
            Check(new(0, 2, [new(FxOp.Aten, 0, Call: new(op, "", [0, 1], new(new AtenInteger("dim", -1))))], [2]),
                x, op == "index_select" ? new(FxElementType.Int64, [4], ids) : indices);
        // Reuse a single index tensor and accumulate two independent paths to the same table.
        Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("embedding", "", [0, 1], new())),
            new(FxOp.Aten, 0, Call: new("embedding", "", [0, 1], new())), new(FxOp.Add, 2, 3)], [4]), x, indices);
        // A repeated source in the stack needs both cotangent slices.
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("stack", "", [0, 0],
            new(new AtenInteger("dim", -1))))], [1]), x);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("roll", "", [0],
            new(new AtenIntegers("shifts", [-1, 2]), new AtenIntegers("dims", [-1, 0]))))], [1]), weights);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("rot90", "", [0],
            new(new AtenInteger("k", -1))))], [1]), weights);
        var line = Tensor([2], [.4f, -.3f]);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("pdist", "", [0], new()))], [1]), weights);
        Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("cdist", "", [0, 1], new()))], [2]), x, weights);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("cdist", "", [0, 0], new()))], [1]), weights);
        foreach (int axis in new[] { 0, 1 })
            Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("_weight_norm", "", [0, 1],
                new(new AtenInteger("dim", axis))))], [2]), x, Tensor(axis == 0 ? [2, 1] : [1, 2], [.5f, -.25f]));
        var index = new AtenArguments(new AtenInteger("dim", -1), new AtenInteger("index", -1));
        var stride = new AtenArguments(new AtenInteger("dim", 1), new AtenInteger("step", 2));
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("select_copy", "int", [0], index))], [1]), x);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("slice_copy", "Tensor", [0], stride))], [1]), x);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("narrow_copy", "", [0],
            new(new AtenInteger("dim", 0), new AtenInteger("start", -1), new AtenInteger("length", 1))))], [1]), x);
        Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("select_scatter", "", [0, 1], index))], [2]), x, line);
        Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("slice_scatter", "", [0, 1], stride))], [2]), x, Tensor([2, 1], [.2f, -.3f]));
        var imageGroup = Tensor([2, 2, 2], [-.3f, .4f, .1f, 1, .2f, -.55f, .17f, .63f]);
        var offsets = Tensor([2], [.1f, -.25f]);
        foreach (int groups in new[] { 1, 2 })
            Check(new(0, 3, [new(FxOp.Aten, 0, Call: new("group_norm", "", [0, 1, 2],
                new(new AtenInteger("num_groups", groups), new AtenNumber("eps", .25))))], [3]),
                imageGroup, line, offsets);
        Check(new(0, 3, [new(FxOp.Aten, 0, Call: new("instance_norm", "", [0, 1, 2],
            new(new AtenFlag("use_input_stats", true), new AtenNumber("momentum", .1),
                new AtenNumber("eps", .25), new AtenFlag("cudnn_enabled", false))))], [3]), imageGroup, line, offsets);
        var shifted = new AtenArguments(new AtenInteger("offset", -1));
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("diag", "", [0], new()))], [1]), x);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("diag", "", [0], new(new AtenInteger("diagonal", 1))))], [1]), line);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("diag_embed", "", [0], shifted))], [1]), line);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("diagonal_copy", "", [0], shifted))], [1]), x);
        Check(new(0, 1, [new(FxOp.Aten, 0, Call: new("trace", "", [0], new()))], [1]), x);
        Check(new(0, 2, [new(FxOp.Aten, 0, Call: new("diagonal_scatter", "", [0, 1], new()))], [2]), x, line);
        Console.WriteLine($"PASS {count} FX directional derivatives against central differences, including linear, softmax, activations, losses, patches and permutations.");

        void Check(FxRegion region, params FxTensor[] inputs)
        {
            var forward = runtime.Execute(FxGradients.Forward(region), inputs, default);
            FxTensor[] seeds = region.Outputs.Select(index =>
            {
                var value = forward[index - inputs.Length];
                return Tensor(value.Shape, Enumerable.Range(1, value.Data.Length / sizeof(float))
                    .Select(k => .13f * k).ToArray());
            }).ToArray();
            var backward = FxGradients.Backward(region, [.. inputs, .. forward], seeds);
            var results = runtime.Execute(backward.Region, backward.Inputs, default);
            bool fixedLabel = region.Steps is [{ Call.Name: "soft_margin_loss" }];
            if (results.Count != inputs.Count(t => t.Type == FxElementType.Float32) - (fixedLabel ? 1 : 0))
                throw new InvalidDataException("A derivative was dropped or a fixed argument received a gradient.");
            int position = 0;
            for (int i = 0; i < inputs.Length; ++i)
            {
                if (inputs[i].Type != FxElementType.Float32 || fixedLabel && i == 1) continue;
                var gradient = results[position++];
                if (!inputs[i].Shape.SequenceEqual(gradient.Shape))
                    throw new InvalidDataException($"Gradient shape mismatch for {region.Steps[0].Op}.");
                var data = Values(inputs[i]);
                for (int j = 0; j < data.Length; ++j)
                {
                    const float delta = .001f;
                    var original = data[j];
                    data[j] = original + delta;
                    double right = Objective();
                    data[j] = original - delta;
                    double left = Objective();
                    data[j] = original;
                    double expected = (right - left) / (2 * delta);
                    float actual = Values(gradient)[j];
                    if (!(Math.Abs(actual - expected) <= .0006 + .001 * Math.Abs(expected)))
                        throw new InvalidDataException($"{region.Steps[0].Op} input {i} element {j}: {actual} vs {expected}");
                    ++count;
                }
            }

            double Objective()
            {
                var outputs = runtime.Execute(region, inputs, default);
                double sum = 0;
                for (int i = 0; i < outputs.Count; ++i)
                {
                    var value = Values(outputs[i]);
                    var seed = Values(seeds[i]);
                    for (int j = 0; j < value.Length; ++j) sum += (double)value[j] * seed[j];
                }
                return sum;
            }
        }
    }

    private static Span<float> Values(FxTensor tensor) => MemoryMarshal.Cast<byte, float>(tensor.Data);
    private static FxTensor Tensor(int[] shape, ReadOnlySpan<float> values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values).ToArray());
}
