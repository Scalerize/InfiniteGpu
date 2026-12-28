using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class LossOracle
{
    internal const int Writes = 6;
    internal const int GradientCalls = 4 * 3 * 2;
    internal const int Count = 4 * (3 + 3 + 1) + 3 * 3 + Writes;

    internal static bool Includes(LibrarySchema schema) =>
        AtenOperations.Kind(schema) is >= OperationKind.AbsoluteLoss and <= OperationKind.SmoothL1LossGradient;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "regression loss and first derivative", Count, Includes, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "loss and both gradients", GradientCalls,
            schema => !schema.WritesState && AtenOperations.Kind(schema) is >= OperationKind.AbsoluteLoss
                and <= OperationKind.SmoothL1Loss,
            schema => Cases(schema).Where(sample => sample.Functional), gradients: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool gradient = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        for (int mode = 0; mode < (schema.WritesState ? 1 : 3); ++mode)
        {
            var sample = Sample(schema.Name, gradient, mode);
            yield return sample;
            if (!gradient && !schema.WritesState) yield return sample with { Functional = true };
        }
        if (!gradient && !schema.WritesState) yield return Sample(schema.Name, false, 1, defaults: true);
    }

    private static TensorCase Sample(string name, bool gradient, int mode, bool defaults = false)
    {
        string family = gradient ? name[..^"_backward".Length] : name;
        int[] shape = [2, 4], reduced = mode == 0 ? shape : [];
        float[] residuals = [-2, -.5f, -.25f, 0, .25f, .5f, 1.5f, 2];
        float[] target = [.25f, -1, .5f, 2, -1, 0, 1.5f, .5f];
        float[] prediction = target.Zip(residuals, (label, error) => label + error).ToArray();
        float[] seed = mode == 0 ? [-1, 2, -3, 4, 5, -.5f, .25f, 0] : [2];
        float edge = defaults ? 1 : .5f;
        var attributes = new List<AtenArgument>();
        if (!defaults)
        {
            attributes.Add(new AtenInteger("reduction", mode));
            if (family == "huber_loss") attributes.Add(new AtenNumber("delta", edge));
            if (family == "smooth_l1_loss") attributes.Add(new AtenNumber("beta", edge));
        }
        // Compute the robust loss from the capped absolute distance and its tail.
        // This reference does not use either backend's comparison at the transition.
        float[] expected = new float[residuals.Length];
        for (int i = 0; i < residuals.Length; ++i)
        {
            float d = residuals[i], a = Math.Abs(d), core = Math.Min(a, edge);
            float huber = core * core / 2 + (a - core) * edge;
            if (gradient)
            {
                float factor = mode == 0 ? seed[i] : mode == 1 ? seed[0] / residuals.Length : seed[0];
                expected[i] = factor * (family switch
                {
                    "mse_loss" => 2 * d,
                    "huber_loss" => MathF.CopySign(core, d),
                    "smooth_l1_loss" => MathF.CopySign(core, d) / edge,
                    _ => throw new InvalidDataException()
                });
            }
            else expected[i] = family switch
            {
                "mse_loss" => d * d, "l1_loss" => a, "huber_loss" => huber,
                "smooth_l1_loss" => huber / edge, _ => throw new InvalidDataException()
            };
        }
        if (!gradient && mode != 0) expected = [mode == 1 ? expected.Average() : expected.Sum()];
        FxTensor[] operands = gradient
            ? [Float(reduced, seed), Float(shape, prediction), Float(shape, target)]
            : [Float(shape, prediction), Float(shape, target)];
        return new(operands, new([.. attributes]), expected, gradient ? shape : reduced);

        static FxTensor Float(int[] dimensions, float[] values) =>
            new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }

    internal static void RejectUnsafe()
    {
        var loss = AtenOperations.Resolve("mse_loss", "")!;
        var sample = Cases(loss).First();
        Reject(loss, sample with { Arguments = new(new AtenInteger("reduction", 3)) });
        Reject(loss, sample with { Arguments = new(new AtenInteger("reduction", 1L << 32)) });
        Reject(loss, sample with { Inputs = [sample.Inputs[0], sample.Inputs[1] with { Shape = [8] }] });
        Reject(AtenOperations.Resolve("huber_loss", "")!, sample with { Arguments = new(new AtenNumber("delta", -1)) });
        Reject(AtenOperations.Resolve("smooth_l1_loss", "")!, sample with { Arguments = new(new AtenNumber("beta", 0)) });
        var derivative = AtenOperations.Resolve("mse_loss_backward", "")!;
        Reject(derivative, Cases(derivative).First() with { Arguments = new(new AtenInteger("reduction", 1)) });
        Reject(AtenOperations.Resolve("mse_loss", "out")!, sample with { Arguments = new(new AtenInteger("reduction", 1)) });
        Reject(AtenOperations.Resolve("mse_loss", "out")!, sample, training: true);
        var forward = sample.Region(loss);
        var bound = FxBinding.ForExecution(forward, sample.Inputs, 4096, true, default);
        FxGradients.CheckBackwardBudget(forward, bound);
        Reject(loss, sample, training: true, budget: bound.Program.TensorBytes - 1);
        var reverse = FxGradients.Backward(forward, [.. sample.Inputs, sample.Inputs[0]], [sample.Inputs[0]]);
        var gradient = FxBinding.ForExecution(reverse.Region, reverse.Inputs, 4096, true, default);
        if (gradient.Outputs.Count != 2 || reverse.Inputs.Length != 3)
            throw new InvalidDataException("A saved loss was sent back or a gradient was dropped.");
        try
        {
            _ = FxBinding.ForExecution(reverse.Region, reverse.Inputs, gradient.Program.TensorBytes - 1, true, default);
            throw new InvalidOperationException("The backward workspace exceeded its reservation.");
        }
        catch (InvalidDataException) { }
        // Two equal shapes share the backing allocation to test the physical
        // return budget with a small fixture. Each tensor still travels in full.
        int length = FxTensor.MaximumBytes / sizeof(float) / 3 + 1;
        var large = new FxTensor(FxElementType.Float32, [length], new byte[length * sizeof(float)]);
        Reject(loss, sample with { Inputs = [large, large] }, training: true, budget: FxBinding.DesktopRegionBytes);

        // Here the inputs and result fit, but the additional unreduced loss
        // cotangent would overflow the next call. Refuse before its forward pass.
        int width = FxTensor.MaximumBytes / sizeof(float) / 4 + 1;
        var edge = new FxTensor(FxElementType.Float32, [width], new byte[width * sizeof(float)]);
        var binding = FxBinding.ForExecution(forward, [edge, edge], FxBinding.DesktopRegionBytes, true, default);
        try
        {
            FxGradients.CheckBackwardBudget(forward, binding);
            throw new InvalidOperationException("A future loss cotangent exceeded the transfer limit.");
        }
        catch (InvalidDataException) { }

        static void Reject(LibrarySchema schema, TensorCase fixture, bool training = false, long budget = 4096)
        {
            try { _ = FxBinding.ForExecution(fixture.Region(schema), fixture.Inputs, budget, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe loss or cotangent accepted.");
        }
    }
}
