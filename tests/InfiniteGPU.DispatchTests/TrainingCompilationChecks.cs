using InfiniteGPU.Backend.Features.Pricing.Domain;

namespace InfiniteGPU.DispatchTests;

internal static class TrainingCompilationChecks
{
    internal static void Run(RateCard rates)
    {
        const long gib = 1L << 30;
        var compiler = new Meter("cpu", 1, gib, 0, false, Phase: "compile");
        var stage = compiler with { Phase = "training-stage" };
        var step = compiler with { Phase = "training-step" };
        var reduction = compiler with { Phase = "training-aggregate" };
        var onnx = rates.Compute(2, gib, 0, false, false, true, "onnx");
        var decoder = rates.Compute(2, gib, 0, false, false, true, "language");

        foreach (var quote in new[] { onnx, rates.Compute(2, 9 * gib, 0, false, false, true, "onnx") })
        {
            foreach (bool personal in new[] { false, true })
            {
                var price = FrozenPrice.Restore(quote.Freeze());
                var reports = new[] { compiler, stage, compiler, step, reduction };
                var lines = UsefulWork.Settle(price, reports.Select(m => new Contribution(Guid.NewGuid(), m, personal)).ToArray());
                if (!lines.Select(l => l.Weight).SequenceEqual([.025m, .425m, .025m, .425m, .10m]) ||
                    lines.Any(l => l.Engine != "cpu" || l.VideoFraction != 0) || lines.Sum(l => l.Debit) > price.Maximum ||
                    (personal ? lines.Any(l => l.Debit != 0 || l.Credit != 0) : lines.Any(l => l.Debit <= 0)))
                    throw new InvalidDataException("A CPU training compiler changed the step price or the fixed pools.");
            }
        }

        foreach (var invalid in new[]
        {
            compiler with { Engine = "gpu" }, compiler with { Engine = "npu" }, compiler with { Engine = "unknown" },
            compiler with { Shared = true }, compiler with { VideoBytes = 1 }, compiler with { VideoBytes = -1 },
            compiler with { Input = 1 }, compiler with { Output = 1 }, compiler with { RegionPhase = "forward" },
            compiler with { PortableProfile = "unverified" }, compiler with { Phase = "inference" }
        })
            Reject(onnx, invalid, step);
        Reject(decoder, compiler, step with { Phase = "language-stage", Input = 1 });
        foreach (var price in new[]
        {
            onnx with { Profile = "gpu", VideoBytes = gib }, onnx with { Profile = "unified" },
            onnx with { TrainingSource = null }, onnx with { TrainingSource = "unknown" }
        })
            if (TrainingBilling.ValidMeter(price, compiler))
                throw new InvalidDataException("A compiler accepted an unqualified training quote.");
        // The ONNX inference compiler runs on CPU even when the inference stages use an accelerator.
        foreach (var inference in new[]
        {
            rates.Compute(1, gib, 0, false, false), rates.Compute(1, gib, gib, true, false),
            rates.Compute(1, gib, 0, false, true)
        })
            if (!TrainingBilling.ValidMeter(inference, compiler))
                throw new InvalidDataException("A CPU compiler lost its ONNX inference authorization.");
        Console.WriteLine("PASS CPU compilation, ONNX step and reduction pools, unqualified compilers rejected.");
    }

    private static void Reject(FrozenPrice price, Meter compiler, Meter validWorker)
    {
        try { UsefulWork.Settle(price, [new(Guid.NewGuid(), compiler), new(Guid.NewGuid(), validWorker)]); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An unauthorized compiler was paid.");
    }
}
