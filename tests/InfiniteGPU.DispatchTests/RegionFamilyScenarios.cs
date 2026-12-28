using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionCalibration = InfiniteGPU.Runtime.RegionCalibration;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const long SmallWork = 100_000, LargeWork = 64_000_000;

    private static KernelTiming SampleTiming(string family, long large, long small = 10_000) =>
        new(family, SmallWork, LargeWork, small, large, 1000, 100, 0);

    private async Task CheckFamilyPlacementAsync(AppDbContext db, RateCard card)
    {
        var baseline = Hardware(execution: "gpu", tops: 1) with
        {
            AutomaticOnnx = true, LogicalRegionPhases = true, GpuEstimatedTops = 20,
            NpuName = "NPU", NpuVerified = true, NpuEstimatedTops = 50
        };
        // Same total work and same nominal TOPS in every trial. Only measured shapes, setup
        // and copies differ. A zero run is a failed observation, never a free operation.
        var timings = new OnnxTimingsDto(
            [SampleTiming("MatMul", 4_000_000), SampleTiming("Gemm", 4_000_000),
             SampleTiming("Conv", 4_000_000), SampleTiming("ConvTranspose", 4_000_000),
             SampleTiming("Attention", 4_000_000)],
            [SampleTiming("MatMul", 20_000, 0), SampleTiming("Gemm", 0), SampleTiming("Conv", 0),
             SampleTiming("ConvTranspose", 10_000) with { Setup = 10_000_000 },
             SampleTiming("Attention", 20_000) with { CopyPerByte = 2000 }],
            [SampleTiming("MatMul", 0, 0), SampleTiming("Gemm", 30_000) with { Setup = 1_200_000 },
             SampleTiming("Conv", 0), SampleTiming("ConvTranspose", 0), SampleTiming("Attention", 0)]);
        var profiled = baseline with { Engines = Present(baseline.Engines) with { OnnxTimings = timings } };
        Require(WorkerRegistration.IsCurrent(profiled));

        // One startup, one dispatch and the highest boundary-copy cost. Unmeasured work keeps the prior.
        var pair = new Fp32Workload(LargeWork, 0, 0, 0, LargeWork);
        double expected = (19_900 + 19_900 + 1100 + 4096 * 2000) / (double)TimeSpan.TicksPerSecond;
        var measured = RegionCalibration.EstimateSeconds(pair, timings.Gpu, 2 * LargeWork, 4096, 1e12, 1, 1, true);
        Require(Math.Abs(expected - measured) < 1e-12);
        Require(new Fp32Workload(long.MaxValue, 0, 0, 0, 0).Fits(long.MaxValue));
        Require(!new Fp32Workload(long.MaxValue, 1, 0, 0, 0).Fits(long.MaxValue));
        Require(double.IsPositiveInfinity(RegionCalibration.EstimateSeconds(
            new(LargeWork, LargeWork, 0, 0, 0), timings.Gpu, 2 * LargeWork, 4096, 1e12, 0, 0, true)));

        foreach (var target in new[] { RunTarget.Network, RunTarget.Personal, RunTarget.Mixed })
        {
            string owner = target == RunTarget.Personal ? Requester : Provider;
            var worker = await ConnectAsync(db, "profiled-arithmetic-" + target, owner, profiled);
            LiveWorkers.Register(worker);
            try
            {
                var job = Jobs();
                var run = new RunContext { Target = target };

                async Task ChooseAsync(string family, long operations, string engine, long bytes = 4096,
                    string phase = "inference", bool fp32 = true)
                {
                    var work = RegionHint(operations) with
                    {
                        Arithmetic = default(Fp32Workload).Add(family, operations),
                        TensorBytes = bytes, Phase = phase, Float32Only = fp32
                    };
                    var choice = await RegionPlacement.SelectAsync(db, run, job, new(), card, GiB, 128, work, _limits, _ct);
                    bool gpu = engine == "gpu", npu = engine == "npu";
                    var price = run.PriceForTarget(card.Compute(1, GiB, gpu ? GiB : 0, gpu, npu));
                    Require(choice.Device == worker.Id && choice.Gpu == gpu && choice.Npu == npu &&
                        choice.Profile.CpuOnly == (!gpu && !npu) && choice.Price.Maximum == price.Maximum &&
                        choice.Price.Profile == price.Profile, $"Incorrect {target} placement for {family} {operations} {phase}.");
                }

                await ChooseAsync("MatMul", SmallWork, "cpu");
                await ChooseAsync("MatMul", LargeWork, "gpu");
                await ChooseAsync("Gemm", LargeWork, "npu");
                await ChooseAsync("Conv", LargeWork, "cpu");
                await ChooseAsync("ConvTranspose", LargeWork, "cpu");
                await ChooseAsync("Attention", LargeWork, "gpu", bytes: 1024);
                await ChooseAsync("Attention", LargeWork, "cpu");
                await ChooseAsync("MatMul", LargeWork, "cpu", phase: "forward");
                await ChooseAsync("Gemm", LargeWork, "cpu", phase: "backward");
                await ChooseAsync("Gemm", LargeWork, "cpu", fp32: false);
                // Run each simulated profile through the same arithmetic function as the
                // worker. A local compiled session saves setup, never dispatch or copies.
                CheckLaunch("Conv", timings.Cpu, false, 4_001_000, 4_000_000);
                CheckLaunch("MatMul", timings.Gpu, true, 21_000, 20_000);
                CheckLaunch("Gemm", timings.Npu, true, 1_230_000, 30_000);
                CheckLaunch("ConvTranspose", timings.Gpu, true, 10_010_000, 10_000);
                CheckLaunch("Attention", timings.Gpu, true, 8_213_000, 8_212_000);
                Console.WriteLine($"PASS simulated {target} cold/warm ms CPU 400.1/400 GPU 2.1/2 NPU 123/3. GPU ConvTranspose cold 1001 ms loses to CPU. Warm estimate requires a compiled session.");
                Console.WriteLine($"PASS region {target} FP32 families, failed sizes, setup, copies, CPU training and unchanged prices.");
            }
            finally { LiveWorkers.Remove(worker); }
        }

        static void CheckLaunch(string family, KernelTiming[] samples, bool accelerator, long cold, long warm)
        {
            double Ticks(bool compiled) => TimeSpan.TicksPerSecond * RegionCalibration.EstimateSeconds(
                default(Fp32Workload).Add(family, LargeWork), samples, LargeWork, 4096,
                1e12, .5, .25, accelerator, compiled: compiled);
            Require(Math.Abs(Ticks(false) - cold) < 1e-6 && Math.Abs(Ticks(true) - warm) < 1e-6);
        }
    }
}
