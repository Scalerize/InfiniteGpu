using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

internal static class StackedProjectionChecks
{
    internal static void Run()
    {
        long initial = Tensor.TotalCount;
        var a = new ConstantRows(3, 1);
        var b = new ConstantRows(5, 2);
        var c = new ConstantRows(7, 3);
        if (StackedProjectionRows.Create(a, new ConstantRows(5, 2) { ActivationScale = .01f }) != null ||
            StackedProjectionRows.Create(a, new ConstantRows(5, 2) { Transposed = true }) != null)
            throw new InvalidDataException("Incompatible input calibration or storage.");
        var rows = StackedProjectionRows.Create(a, b, c) ?? throw new InvalidDataException("Missing projection group.");
        var policy = new FusionPolicy();
        var profile = policy.ForGradient(8, ProjectionMode.Tiled).Choice;
        var resident = policy.ForGradient(8).Choice;
        int samples = resident.Remaining;
        policy.ForRows(8).Reject();
        if (policy.ForRows(8, ProjectionMode.Tiled).Decided)
            throw new InvalidDataException("A resident inference decision leaked into the tiled path.");
        profile.Register(100);
        var step = new FrozenMatrix.GradientStep();
        var projection = new FrozenMatrix(rows, false, step);
        for (int pass = 0; pass < 2; pass++)
        {
            using var scope = NewDisposeScope();
            using var cancel = new CancellationTokenSource();
            step.Reset();
            step.Cancellation = cancel.Token;
            var input = ones(8, rows.Columns, requires_grad: true);
            var trial = policy.Begin(8, 3, true, mode: ProjectionMode.Tiled);
            if (!trial.Fused || trial.Timing == null) throw new InvalidDataException("Missing gradient trial.");
            var output = projection.Project(input, null, cancel.Token, null, null, trial.Timing);
            trial.End();
            var split = output.split(rows.Sections, 1);
            if (pass == 0) b.Interrupt = cancel;
            cat(split, 1).backward([ones_like(output)]);
            if (pass == 0)
            {
                b.Interrupt = null;
                if (!step.Failed || trial.Timing.Ready) throw new InvalidDataException("A cancelled sample completed.");
                try { step.Check(); }
                catch (OperationCanceledException e) when (e.CancellationToken == cancel.Token)
                {
                    policy.DiscardPending();
                    continue;
                }
                throw new InvalidDataException("The read cancellation was lost.");
            }
            step.Check();
            if (!trial.Timing.Ready || (input.grad! - 34).abs().max().item<float>() != 0)
                throw new InvalidDataException("Wrong grouped derivative after cancellation.");
        }
        if (resident.Remaining != samples || profile.Remaining != samples - 2)
            throw new InvalidDataException("A cancelled sample or a different storage mode altered the profile.");
        if (Tensor.TotalCount != initial) throw new InvalidDataException("A cancelled projection retained tensors.");
        Console.WriteLine("PASS grouped gradient interruption, cleanup, retry and exact derivative.");
    }

    private sealed class ConstantRows(int rows, float value) : IBFloat16Rows
    {
        public int Rows { get; } = rows;
        public int Columns => 32;
        public bool Transposed { get; init; }
        public float? ActivationScale { get; init; }
        public bool SupportsBFloat16 => false;
        internal CancellationTokenSource? Interrupt { get; set; }
        public void ReadRows(int first, int count, Span<float> target, CancellationToken ct)
        {
            Interrupt?.Cancel();
            ct.ThrowIfCancellationRequested();
            target.Fill(value);
        }

        public void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken ct) =>
            throw new NotSupportedException();

        public void Dispose() { }
    }
}
