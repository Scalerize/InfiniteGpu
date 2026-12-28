using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;

internal static class KernelIsolationTests
{
    internal static async Task RunAsync()
    {
        var id = Guid.NewGuid();
        var owner = new KernelBinding(1_010_500, 101, id); // Separate Android work profile.
        const int isolated = 1_099_500;
        if (KernelBinding.Parse(owner.Action, isolated, 202) != owner) throw new InvalidDataException();
        owner.CheckCaller(owner.Uid, owner.Pid, id);
        Reject(() => owner.CheckCaller(owner.Uid, 201, id));
        Reject(() => owner.CheckCaller(owner.Uid + 1, owner.Pid, id));
        Reject(() => owner.CheckCaller(owner.Uid, owner.Pid, Guid.NewGuid()));
        Reject(() => owner.CheckWorker(owner.Uid, 202, id));
        Reject(() => owner.CheckWorker(isolated, owner.Pid, id));
        Reject(() => owner.CheckWorker(99_500, 202, id));
        Reject(() => owner.CheckWorker(isolated, 202, Guid.Empty));
        Reject(() => KernelBinding.Parse(owner.Action + "/", isolated, 202));
        Reject(() => KernelBinding.Parse((owner with { Nonce = Guid.Empty }).Action, isolated, 202));
        Reject(() => KernelBinding.Parse((owner with { Uid = 1_001_000 }).Action, isolated, 202));

        var gpu = new ExecutionTarget(Processor.Gpu, "Vulkan");
        var npu = new ExecutionTarget(Processor.Npu, "LiteRT");
        var request = new KernelEvidence([gpu, npu], "Renderer");
        using var buffer = new MemoryStream();
        KernelWire.SendQualification(buffer, id, request);
        buffer.Position = 0;
        var parsed = KernelWire.ReceiveQualification(buffer, id);
        if (!request.Targets.SequenceEqual(parsed.Targets) || request.VulkanRenderer != parsed.VulkanRenderer)
            throw new InvalidDataException();
        Reject(() => KernelWire.SendQualification(buffer, id, new([gpu, gpu], "Renderer")));
        Reject(() => KernelWire.SendQualification(buffer, id, new([npu], "Renderer")));
        Reject(() => KernelWire.SendQualification(buffer, id, new([new(Processor.Cpu, "CPU")], null)));
        buffer.Position = 0;
        Reject(() => KernelWire.ReceiveQualification(buffer, Guid.NewGuid()));
        buffer.Position = buffer.Length;
        buffer.WriteByte(0);
        buffer.Position = 0;
        Reject(() => KernelWire.ReceiveQualification(buffer, id));
        buffer.SetLength(0);
        KernelWire.SendMeasurements(buffer, id, [3, 0]);
        buffer.Position = 0;
        if (KernelWire.ReceiveMeasurements(buffer, id, 2) is not [3, 0]) throw new InvalidDataException();
        buffer.Position = 0;
        Reject(() => KernelWire.ReceiveMeasurements(buffer, id, 1));
        buffer.Position = buffer.Length - 8;
        buffer.Write(BitConverter.GetBytes(double.NaN));
        buffer.Position = 0;
        Reject(() => KernelWire.ReceiveMeasurements(buffer, id, 2));
        Reject(() => KernelWire.SendMeasurements(buffer, id, [double.PositiveInfinity]));
        Reject(() => KernelWire.SendMeasurements(buffer, id, [-1]));

        var capacity = new PhoneResources(8L << 30, 4L << 30, 1L << 30, 64L << 30, 40L << 30, 8,
            90, true, false, true, true, true, false, new DeviceMeasurementsDto
            {
                MetricsVersion = 2, CalibratedAt = DateTimeOffset.UtcNow, CpuGflops = 12,
                GpuName = "GPU", GpuGflops = 240, NpuName = "NPU", NpuGflops = 300, NpuVerified = true
            }, SharingAllowed: true, Idle: true,
            Acceleration: new([gpu, npu], (_, _) => [], () => true));
        var settings = new ShareSettings(1, 1, 1, Direct: false, Accelerators: true, 0.125m, 2);
        if (capacity.Offer(settings) is not { AutomaticOnnx: true, NpuVerified: true, Engines.GpuVerified: true })
            throw new InvalidDataException("The host fixture must offer GPU and NPU before isolation.");
        foreach (bool allowGpu in new[] { false, true })
        foreach (bool allowNpu in new[] { false, true })
        {
            int calls = 0;
            string renderer = "Renderer";
            var proof = new KernelQualification(() => renderer, (input, _) =>
            {
                calls++;
                if (!input.Targets.SequenceEqual(request.Targets)) throw new InvalidDataException();
                return Task.FromResult(new double[] { allowGpu ? 64 : 0, allowNpu ? 80 : 0 });
            });
            var disabled = await proof.RestrictAsync(capacity, settings with { Accelerators = false }, true, default);
            var early = await proof.RestrictAsync(capacity, settings, false, default);
            if (calls != 0 || early.Acceleration != null || disabled.Acceleration != null) throw new InvalidDataException();
            var qualified = await proof.RestrictAsync(capacity, settings, true, default);
            var lease = await proof.RestrictAsync(capacity, settings, false, default);
            foreach (var sample in new[] { qualified, lease })
            {
                var offer = sample.Offer(settings);
                if (offer.Engines?.GpuVerified != allowGpu || offer.NpuVerified != allowNpu ||
                    offer.GpuEstimatedTops != (allowGpu ? 0.064 : null) || offer.NpuEstimatedTops != (allowNpu ? 0.08 : null))
                    throw new InvalidDataException();
            }
            renderer = "Replacement";
            var stale = await proof.RestrictAsync(capacity, settings, false, default);
            if (calls != 1 || stale.Acceleration != null) throw new InvalidDataException();
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            try
            {
                await proof.RestrictAsync(capacity, settings, true, cancellation.Token);
                throw new InvalidDataException();
            }
            catch (OperationCanceledException) when (calls == 1) { }
            renderer = "Renderer";
            if ((await proof.RestrictAsync(capacity, settings, false, default)).Acceleration != null || calls != 1)
                throw new InvalidDataException("A previous driver profile was revived by a lease.");
            await proof.RestrictAsync(capacity, settings, true, default);
            await proof.RestrictAsync(capacity, settings with { Accelerators = false }, true, default);
            if ((await proof.RestrictAsync(capacity, settings, false, default)).Acceleration != null || calls != 2)
                throw new InvalidDataException("Renewed permission reused a withdrawn qualification.");
            await proof.RestrictAsync(capacity, settings, true, default);
            var fresh = capacity with
            {
                Calibration = capacity.Calibration! with { CalibratedAt = capacity.Calibration!.CalibratedAt!.Value.AddSeconds(1) }
            };
            if ((await proof.RestrictAsync(fresh, settings, false, default)).Acceleration != null || calls != 3)
                throw new InvalidDataException("A new calibration inherited an old measurement.");
            var renewed = await proof.RestrictAsync(fresh, settings, true, default);
            var valid = await proof.RestrictAsync(fresh, settings, false, default);
            if (calls != 4 || renewed.Offer(settings).NpuVerified != allowNpu || valid.Offer(settings).Engines?.GpuVerified != allowGpu)
                throw new InvalidDataException("Fresh qualification did not survive its first lease.");
        }
        Console.WriteLine("PASS isolated Binder identity, exact qualification wire, per-UID CPU/GPU/NPU rights, " +
            "cancellation, grant, renderer and calibration renewal only while idle.");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted an invalid kernel binding or measurement.");
    }
}
