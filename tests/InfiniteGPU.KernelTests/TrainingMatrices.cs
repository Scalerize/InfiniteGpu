using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

internal static class TrainingMatrices
{
    internal static void Run(CancellationToken ct)
    {
        const int rows = 384, width = 512, outputs = 768;
        var shape = new MatrixShape(rows, width, outputs);
        var gradientShape = shape.ForInputGradient();
        long limit = Math.Max(shape.TrialBytes, gradientShape.TrialBytes);
        if (!shape.WorthMeasuring || !gradientShape.WorthMeasuring)
            throw new InvalidOperationException("The test shape no longer exercises both paths.");

        using var scope = NewDisposeScope();
        var values = randn(rows, width);
        var weights = randn(outputs, width).mul_(1 / Math.Sqrt(width));
        var bias = randn(outputs).mul_(0.1);
        var upstream = randn(rows, outputs);
        var reference = F.linear(values, weights, bias);
        var derivative = upstream.mm(weights);
        Check(limit, 1e-5, false);
        Check(limit, 1e-20, true);
        Check(Math.Min(shape.TrialBytes, gradientShape.TrialBytes) - 1, 1e-5, true);
        Check(limit, 1e-5, true, new Device());
        CheckSelected();
        CheckFusionOrder();
        return;

        void CheckSelected()
        {
            // Timing is hardware dependent. Replay measured-pair ordering with a deterministic
            // win to exercise the cached products on machines where native BLAS always wins.
            long bytes = limit + shape.TransformBytes;
            using var matrix = new AdaptiveMatrix(bytes);
            var probe = values.detach().requires_grad_(true);
            if (matrix.CanTrain(probe, weights, bias) || matrix.Choices.Count() != 2)
                throw new InvalidOperationException("The first call should use native autograd.");
            long initial = Tensor.TotalCount;
            ReplayWins(matrix);
            double forward = 0, backward = 0;
            for (int step = 0; step < 3; step++)
            {
                using var pass = NewDisposeScope();
                var input = values.detach().requires_grad_(true);
                var output = FrozenLinear.Project(input, weights, bias, null, matrix);
                output.backward([upstream]);
                forward = Math.Max(forward, Relative(output, reference));
                backward = Math.Max(backward, Relative(input.grad!, derivative));
            }
            if (matrix.FastCalls != 6 || matrix.SelectedCount != 2 || matrix.MaximumBytes > bytes ||
                matrix.RetainedBytes != 2 * shape.TransformBytes || !double.IsFinite(forward + backward) ||
                Math.Max(forward, backward) > 1e-5)
                throw new ArithmeticException("The selected forward or gradient path changed its result or budget.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                replay = true, matrix.FastCalls, matrix.RetainedBytes, matrix.MaximumBytes, forward, backward
            }));
            matrix.ClearCache();
            if (matrix.RetainedBytes != 0 || Tensor.TotalCount != initial)
                throw new InvalidOperationException("A cancelled matrix pass retained native storage.");
        }

        void Check(long bytes, double tolerance, bool exact, Device? device = null)
        {
            using var matrix = new AdaptiveMatrix(bytes, tolerance);
            var expected = device == null ? reference : F.linear(values, weights).add_(bias);
            double forward = 0, backward = 0;
            const int iterations = 17;
            for (int step = 0; step < iterations; step++)
            {
                ct.ThrowIfCancellationRequested();
                using var pass = NewDisposeScope();
                matrix.BeginTrainingPass();
                int before = matrix.Trials;
                var input = values.detach().requires_grad_(true);
                var output = FrozenLinear.Project(input, weights, bias, device, matrix);
                output.backward([upstream]);
                var gradient = input.grad ?? throw new InvalidOperationException("Missing input gradient.");
                if (matrix.Trials > before + 1)
                    throw new InvalidOperationException("A short pass ran multiple trial products.");
                forward = Math.Max(forward, Relative(output, expected));
                backward = Math.Max(backward, Relative(gradient, derivative));
                if (weights.grad is not null || bias.grad is not null || !output.requires_grad)
                    throw new InvalidOperationException("Frozen gradients escaped the projection.");
            }
            bool trials = bytes == limit && device == null;
            if (trials != (matrix.Trials > matrix.GradientTrials && matrix.GradientTrials > 0) ||
                matrix.MaximumBytes > bytes || matrix.RetainedBytes > bytes ||
                device != null && (device.Forward != iterations || device.Backward != iterations) ||
                exact && (forward != 0 || backward != 0 || matrix.RetainedBytes != 0) ||
                !double.IsFinite(forward + backward) || Math.Max(forward, backward) > tolerance)
                throw new ArithmeticException("Training projection, resource or fallback mismatch.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                bytes, tolerance, device = device != null, matrix.Trials, matrix.GradientTrials,
                matrix.FastCalls, matrix.SelectedCount, matrix.MaximumBytes, matrix.RetainedBytes,
                matrix.LargestError, forward, backward
            }));
        }
    }

    private static double Relative(Tensor actual, Tensor reference) =>
        (actual - reference).norm().item<float>() / reference.norm().item<float>();

    private static void ReplayWins(AdaptiveMatrix matrix)
    {
        foreach (var choice in matrix.Choices)
            foreach (long ticks in new long[] { 120, 400, 80, 100, 100, 80, 90, 110, 110, 80, 90, 100 })
                choice.Register(ticks);
    }

    internal static async Task AbortAsync(string directory, CancellationToken ct)
    {
        var config = DecoderConfig.Read(directory) with { NumHiddenLayers = 2 };
        const int rows = 256;
        var job = new Workload(rows, rows, AdapterRank: 4, SourceWeightBytes: config.SourceWeightBytes,
            MatrixWorkspaceBytes: MatrixShape.DecoderBytes(config.Shape, rows, 128L << 20, true));
        var definition = new StageDefinition(config, job, new LayerRange(0, 2));
        await using var stage = new DecoderStage(definition, new SafeTensorArchive(directory), 1L << 30, ct: ct);
        var engine = stage.Matrix ?? throw new InvalidOperationException("The model lacks an eligible projection.");
        var snapshot = new DecoderRequest(DecoderOp.Snapshot, Guid.NewGuid());
        var before = (await stage.RunAsync(snapshot, ct)).Checkpoint!;
        long idle = Tensor.TotalCount;
        for (int pass = 0; pass < 3; pass++)
        {
            if (pass == 1) ReplayWins(engine);
            var session = Guid.NewGuid();
            await stage.RunAsync(new DecoderRequest(DecoderOp.Forward, session, Tokens: new int[rows]), ct);
            long retained = engine.RetainedBytes;
            if (pass > 0 && retained == 0) throw new InvalidOperationException("The cache was never populated.");
            try
            {
                await stage.RunAsync(new DecoderRequest(DecoderOp.Loss, session, Tokens: new int[rows]), new(true));
                throw new InvalidOperationException("A cancelled request made progress.");
            }
            catch (OperationCanceledException) { }
            await stage.RunAsync(new DecoderRequest(DecoderOp.Abort, session), ct);
            var after = await stage.RunAsync(snapshot, ct);
            if (engine.RetainedBytes != 0 || Tensor.TotalCount != idle || !before.SequenceEqual(after.Checkpoint!))
                throw new InvalidOperationException("Abort retained a graph, cache or partial update.");
            Console.WriteLine(JsonSerializer.Serialize(new { pass, retained, released = retained - engine.RetainedBytes, idle }));
        }
    }

    private static void CheckFusionOrder()
    {
        var policy = new FusionPolicy();
        var abandoned = policy.Begin(32, 3, true);
        abandoned.End();
        policy.DiscardPending();
        var group = policy.ForGradient(32);
        int samples = group.Choice.Remaining;
        for (int i = 0; i < samples && !group.Choice.Decided; i += 2)
        {
            var batch = new[] { group.Begin(3), group.Begin(3) };
            if (group.Begin(3).Timing != null || batch[0].Fused == batch[1].Fused)
                throw new InvalidOperationException("Fusion did not bound its samples to one pair.");
            foreach (var sample in batch) sample.End();
            foreach (var sample in batch.Reverse())
                for (int part = 0; part < (sample.Fused ? 1 : 3); part++)
                    sample.Timing!.Observe(System.Diagnostics.Stopwatch.GetTimestamp());
        }
        if (!group.Choice.Decided || policy.ForRows(32).Decided || group.Begin(3).Timing != null)
            throw new InvalidOperationException("Fusion samples were lost or mixed with inference.");
    }

    private sealed class Device : IFrozenLinearDevice
    {
        internal int Forward, Backward;

        public bool TryForward(Tensor input, Tensor weight, out Tensor output)
        {
            Forward++;
            output = F.linear(input, weight);
            return true;
        }

        public bool TryBackward(Tensor gradient, Tensor weight, out Tensor output)
        {
            Backward++;
            output = gradient.mm(weight);
            return true;
        }
    }
}
