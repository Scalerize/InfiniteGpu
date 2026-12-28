using System.Collections.Immutable;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Mobile.Bridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Compute.Operators;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

/// <summary>Deterministic timing and grant fixtures. These tests do not attest a physical accelerator.</summary>
internal static class PhoneAccelerationTests
{
    internal static void Run()
    {
        var proof = new DeviceMeasurementsDto
        {
            MetricsVersion = 2, CalibratedAt = DateTimeOffset.UtcNow, CpuGflops = 12,
            GpuName = "GPU", GpuGflops = 240, NpuName = "NPU", NpuGflops = 300, NpuVerified = true
        };
        var settings = new ShareSettings(1, 1, 1, true, true, 0.125m, 2);
        var resources = new PhoneResources(8L << 30, 4L << 30, 1L << 30, 64L << 30, 40L << 30, 8,
            90, true, false, true, true, true, false, proof, SharingAllowed: true, Idle: true);
        CompareDeviceTimes();
        var cpu = new Device(Processor.Cpu) { Delay = 8 };
        var gpu = new Device(Processor.Gpu);
        var npu = new Device(Processor.Npu);
        var region = new TensorRegion([new(ScalarType.Float32, [1])],
            [new(new TensorOperation(OperationKind.Add), [0, 0])], [1], 16);
        byte[][] data = [BitConverter.GetBytes(7f)];
        CheckShapeFilter(region, data, resources, settings);
        int resolved = 0;
        bool permitted = true;
        PhoneAcceleration Devices(params Device[] verified) => new(verified.Select(d => d.Target),
            (_, _) => { resolved++; return [gpu, npu]; }, () => permitted);
        foreach (bool graphics in new[] { false, true })
        foreach (bool neural in new[] { false, true })
        {
            var allowed = new List<Device>();
            if (graphics) allowed.Add(gpu);
            if (neural) allowed.Add(npu);
            var active = resources with { Acceleration = Devices([.. allowed]) };
            var offer = active.Offer(settings);
            Check(offer.ExecutionProvider == (graphics ? "gpu" : neural ? "npu" : "cpu") &&
                offer.AutomaticOnnx == (graphics || neural) && offer.NpuVerified == neural &&
                offer.Engines is { PortableRegions: true, UnifiedMemory: true } profile && profile.GpuVerified == graphics &&
                profile.AcceleratorsAllowed == (graphics || neural) &&
                profile.Limits?.VideoMemoryBytes == (graphics ? PhoneAcceleration.SharedBudget : 0));
            Check(offer.CpuEstimatedTops == 0.012 && offer.GpuEstimatedTops == (graphics ? 0.24 : null) &&
                offer.NpuEstimatedTops == (neural ? 0.3 : null));
            Check(offer.DirectRegions == PhoneDirect.Available && offer.MinimumGrossHourly == 0.125m);
            var disabled = active.Offer(settings with { Accelerators = false, Direct = false });
            Check(disabled is { DirectRegions: false, AutomaticOnnx: false, NpuVerified: false,
                AvailableVideoMemoryBytes: 0, Engines.GpuVerified: false });
            Check(active.Acceleration!.TryExecute(region, data, disabled, new(true, true), default, cpu) == null);
            Check(active.Acceleration.TryExecute(region, data, offer, null, default, cpu) == null);
            Check(active.Acceleration.TryExecute(region, data, offer, new(false, false), default, cpu) == null);
        }
        Check(resolved == 0 && cpu.Runs == 0);
        var all = Devices(gpu, npu);
        var limits = resources with { Acceleration = all };
        var current = limits.Offer(settings);
        Check((limits with { Calibration = null }).Offer(settings).AutomaticOnnx == false);
        Check((limits with { Calibration = proof with { NpuVerified = false, GpuGflops = double.PositiveInfinity } })
            .Offer(settings).AutomaticOnnx == false);
        Check(all.TryExecute(region, data, current with { AvailableVideoMemoryBytes = 1 }, new(true, false),
            default, cpu) == null && resolved == 0);
        permitted = false;
        Check(all.TryExecute(region, data, current, new(true, true), default, cpu) == null && resolved == 0);
        permitted = true;
        var graphicsOnly = all.TryExecute(region, data, current, new(true, false), default, cpu);
        Check(graphicsOnly?.Target.Processor == Processor.Gpu && npu.Runs == 0 && gpu.Payloads == 1 &&
            BitConverter.ToSingle(graphicsOnly.Tensors[0]) == 14f);
        gpu.Invalid = true;
        Check(all.TryExecute(region, data, current, new(true, false), default, cpu) == null);
        var neuralOnly = all.TryExecute(region, data, current, new(true, true), default, cpu);
        Check(neuralOnly?.Target.Processor == Processor.Npu && gpu.Payloads == 1 && npu.Payloads == 1);
        npu.Delay = 50;
        int previous = npu.Runs;
        Check(all.TryExecute(region, data, current, new(false, true), default, cpu) == null);
        Check(npu.Runs == previous + 2);
        npu.Delay = 0;
        npu.Setup = 50;
        Check(all.TryExecute(region, data, current, new(false, true), default, cpu) == null);
        Check(npu.Runs == previous + 2);
        npu.Setup = 0;
        Console.WriteLine("PASS slow setup pruned before dispatch, one timing outlier tolerated.");
        npu.FailProbe = true;
        Check(all.TryExecute(region, data, current, new(false, true), default, cpu) == null && npu.Payloads == 1);
        npu.FailProbe = false;
        npu.FailJob = true;
        try
        {
            _ = all.TryExecute(region, data, current, new(false, true), default, cpu);
            throw new Exception("A real dispatch failure was replayed.");
        }
        catch (InvalidDataException) { }
        Check(npu.Payloads == 2 && cpu.Payloads == 0);
        // One operation followed by five identity edges. The only correct accelerator is
        // fifth in discovery order. Neither order nor region length should veto the winner.
        var chain = new TensorRegion([new(ScalarType.Float32, [1])],
            [new(new TensorOperation(OperationKind.Add), [0, 0]),
             new(new TensorOperation(OperationKind.Identity), [1]),
             new(new TensorOperation(OperationKind.Identity), [2]),
             new(new TensorOperation(OperationKind.Identity), [3]),
             new(new TensorOperation(OperationKind.Identity), [4]),
             new(new TensorOperation(OperationKind.Identity), [5])], [6], 64);
        Device[] alternatives = [.. Enumerable.Range(0, 4)
            .Select(i => new Device(Processor.Gpu, i) { Invalid = true }), new(Processor.Npu, 4)];
        var extended = new PhoneAcceleration(alternatives.Select(item => item.Target),
            (_, _) => alternatives, () => true);
        var decision = extended.TryExecute(chain, data, current, new(true, true), default, cpu);
        Check(decision?.Target == alternatives[4].Target && BitConverter.ToSingle(decision.Tensors[0]) == 14f);
        Check(alternatives.Take(4).All(item => item.Runs == 1 && item.Payloads == 0) &&
            alternatives[4].Payloads == 1 && cpu.Payloads == 0);
        Console.WriteLine("PASS six-step region, fifth device verified, one dispatch.");
        Console.WriteLine("PASS simulated CPU/GPU/NPU profiles, preferences, lease grants, memory, " +
            "exact synthetic results, median timing and no customer replay.");
    }

    private static void CheckShapeFilter(TensorRegion graph, byte[][] data, PhoneResources resources, ShareSettings settings)
    {
        var cpu = new Device(Processor.Cpu) { Delay = 8 };
        var alternate = new Device(Processor.Npu, 1);
        var replaced = new Device(Processor.Npu, 2);
        ExecutionTarget vulkan = new(Processor.Gpu, "Vulkan");
        Device? active = null;
        bool allowed = true;
        int resolutions = 0;
        IEnumerable<IRegionBackend> Resolve(TensorRegion region, Func<bool> ready)
        {
            resolutions++;
            foreach (var item in default(AndroidExecutionTargets).Create(ready, [vulkan], "renderer", region))
                yield return item;
            if (active != null) yield return active;
        }
        var engines = new PhoneAcceleration([vulkan, alternate.Target], Resolve, () => allowed);
        var current = resources with { Acceleration = engines };
        var offer = current.Offer(settings);
        RegionResult? Choose() => engines.TryExecute(graph, data, offer, new(true, true), default, cpu);
        Check(Choose() == null && cpu.Runs == 0 && resolutions == 1);
        active = alternate;
        Check(Choose()?.Target == alternate.Target && cpu.Runs == 3 && resolutions == 2 &&
            alternate.Runs == 4 && alternate.Payloads == 1);
        // A newly discovered device at a different index has no permission from the first measurement.
        active = replaced;
        Check(Choose() == null && cpu.Runs == 3 && resolutions == 3 && replaced.Runs == 0);
        var changed = current with { Acceleration = engines.Restrict([replaced.Target]) };
        Check(changed.Offer(settings) is { AutomaticOnnx: false, NpuVerified: false, GpuName: null });
        active = alternate;
        var denied = current.Offer(settings with { Accelerators = false });
        Check(denied is { AutomaticOnnx: false, NpuVerified: false, GpuName: null } &&
            engines.TryExecute(graph, data, denied, new(true, true), default, cpu) == null);
        allowed = false;
        Check(Choose() == null && resolutions == 3);
        allowed = true;
        Check(Choose()?.Target == alternate.Target && cpu.Runs == 6 && resolutions == 4 && alternate.Payloads == 2);
        Console.WriteLine("PASS unsupported Vulkan shape skips CPU trials, alternative requalified after " +
            "driver and permission changes. Simulated NPU only.");
    }

    private static void CompareDeviceTimes()
    {
        const long bytes = 4096;
        var cpu = PhoneAcceleration.Measured(new(Processor.Cpu, "cpu"), bytes, 10, [89, 90, 91]);
        var gpu = PhoneAcceleration.Measured(new(Processor.Gpu, "gpu"), bytes, 7, [1_000, 91, 92]);
        var npu = PhoneAcceleration.Measured(new(Processor.Npu, "npu"), bytes, 2, [95, 96, 97]);
        Check(RegionPlanner.Select([cpu, gpu], new(null, true))?.Target == gpu.Target);
        Check(RegionPlanner.Select([cpu, gpu, npu], new(null, true))?.Target == npu.Target);
        Check(RegionPlanner.Select([cpu, gpu, npu], new(null, false))?.Target == cpu.Target);
        var cold = PhoneAcceleration.Measured(npu.Target, bytes, 101, [1, 1, 1]);
        var tied = PhoneAcceleration.Measured(gpu.Target, bytes, 10, [90, 90, 90]);
        Check(RegionPlanner.Select([cpu, tied, cold], new(null, true))?.Target == cpu.Target);
        try
        {
            _ = PhoneAcceleration.Measured(gpu.Target, bytes, 0, [0, 5, 5]);
            throw new Exception("Invalid accelerator timings accepted.");
        }
        catch (InvalidDataException) { }
    }

    private static void Check(bool value)
    {
        if (!value) throw new Exception("Invalid accelerator policy.");
    }

    private sealed class Device(Processor processor, int index = 0) : IRegionBackend, ICompiledRegion
    {
        internal int Delay, Setup, Runs, Payloads;
        internal bool Invalid, FailJob, FailProbe;
        public ExecutionTarget Target => new(processor, "test", index);
        public ExecutionTarget? ObservedTarget => Target;
        public ICompiledRegion Compile(TensorRegion region, CancellationToken ct)
        {
            if (Setup > 0) Thread.Sleep(Setup);
            return this;
        }
        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Runs++;
            if (Delay > 0) Thread.Sleep(Delay);
            var input = BitConverter.ToSingle(inputs[0]);
            if (input == 7f)
            {
                Payloads++;
                if (FailJob) throw new InvalidDataException();
            }
            else if (FailProbe) throw new DriverFailure();
            return [BitConverter.GetBytes(Invalid ? 0f : input * 2)];
        }
        public void Dispose() { }
        private sealed class DriverFailure : Exception;
    }
}
