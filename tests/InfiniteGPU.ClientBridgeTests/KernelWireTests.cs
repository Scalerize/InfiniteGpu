using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Region = InfiniteGPU.Runtime.TensorRegion;

internal sealed class TestKernelHost : IKernelHost
{
    public Task<IKernelChannel> OpenAsync(CancellationToken ct) => Task.FromResult<IKernelChannel>(new TestChannel());

    internal sealed class TestChannel : IKernelChannel
    {
        public CancellationToken Disconnected => CancellationToken.None;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct)
        {
            var id = Guid.NewGuid();
            var devices = KernelEvidence.For(call.Limits, acceleration, null);
            using var request = new MemoryStream();
            KernelWire.Send(request, id, call, devices, ct);
            request.Position = 0;
            var (remote, evidence) = KernelWire.Receive(request, id, ct);
            var result = await PhoneKernel.ExecuteAsync(remote.Region, remote.Inputs, remote.Limits, null, ct);
            using var response = new MemoryStream();
            KernelWire.Respond(response, id, remote, evidence, result, ct);
            response.Position = 0;
            return KernelWire.ReadResult(response, id, call, devices, ct);
        }
    }
}

internal static class KernelWireTests
{
    internal static async Task RunAsync()
    {
        await KernelReadinessTests.RunAsync();
        var channel = new TestKernelHost.TestChannel();
        if (!await PortableExecution.ProbeAsync(channel, default)) throw new InvalidDataException();
        var id = Guid.NewGuid();
        var graph = Add(1);
        var call = new KernelCall(PortableRegionGraph.Compile(graph, default), graph, [BitConverter.GetBytes(2f)],
            new(1, false, false), 512L << 20, 256L << 20, graph.TensorBytes);
        var none = new KernelEvidence([], null);
        using var request = new MemoryStream();
        KernelWire.Send(request, id, call, none, default);
        byte[] frame = request.ToArray();
        void Read(byte[] data) => KernelWire.Receive(new MemoryStream(data), id, default);
        CheckFrame(frame, Read);
        Reject(() => KernelWire.Receive(new MemoryStream(frame), Guid.NewGuid(), default));
        Reject(() => Read(WithInt(frame, 20, -1, 8))); // RAM
        Reject(() => Read(WithInt(frame, 28, 1, 8))); // transfer
        Reject(() => Read(WithInt(frame, 36, 7, 8))); // tensors
        Reject(() => Read(WithInt(frame, 44, 5, 1))); // threads
        Reject(() => Read(WithInt(frame, 45, 4, 1))); // permissions
        Reject(() => Read(WithInt(frame, 46, 9, 1))); // targets
        Reject(() => Read(WithInt(frame, 47, KernelWire.LabelBytes + 1, 2)));
        Reject(() => Read(WithInt(frame, 49, PortableRegionGraph.MaximumGraphBytes + 1)));
        Reject(() => Read(WithInt(frame, frame.Length - 4, BitConverter.SingleToInt32Bits(float.NaN))));
        Reject(() => Read(WithInt(frame, 53, -1))); // model
        var grant = new KernelEvidence([new(Processor.Gpu, "Vulkan")], "verified");
        Reject(() => KernelWire.Send(Stream.Null, id, call, grant, default));
        using var proof = new MemoryStream();
        var gpu = call with { Limits = new(1, true, false) };
        KernelWire.Send(proof, id, gpu, grant, default);
        proof.Position = 0;
        var (remote, recovered) = KernelWire.Receive(proof, id, default);
        if (remote.Limits != gpu.Limits || !recovered.Targets.SequenceEqual(grant.Targets) ||
            recovered.VulkanRenderer != grant.VulkanRenderer) throw new InvalidDataException();
        Reject(() => Read(WithInt(proof.ToArray(), 45, 2, 1))); // no GPU permission
        using var response = new MemoryStream();
        var result = await channel.ExecuteAsync(call, null, default);
        if (result.ObservedTarget.Processor != Processor.Cpu ||
            result.Attempts is not [{ InputBytes: 4, OutputBytes: 4 }]) throw new InvalidDataException();
        Reject(() => KernelWire.Respond(Stream.Null, id, call, none, result with { Attempts = [] }, default));
        Reject(() => KernelWire.Respond(Stream.Null, id, call, none, result with
        {
            Attempts = [result.Attempts[0] with { OutputBytes = 1 }]
        }, default));
        KernelWire.Respond(response, id, call, none, result, default);
        void Receive(byte[] data) => KernelWire.ReadResult(new MemoryStream(data), id, call, none, default);
        byte[] reply = response.ToArray();
        CheckFrame(reply, Receive);
        Reject(() => KernelWire.ReadResult(new MemoryStream(reply), Guid.NewGuid(), call, none, default));
        Reject(() => Receive(WithInt(reply, 20, 1, 1))); // unknown target
        Reject(() => Receive(WithInt(reply, 20, 0x81, 1))); // false composite CPU placement
        Reject(() => Receive(WithInt(reply, 20, reply[20] == 0 ? 0x80 : 0, 1))); // wrong CPU engine
        Reject(() => Receive(WithInt(reply, 20, 0xff, 1)));
        Reject(() => Receive(WithInt(reply, 21, -1, 8))); // elapsed
        Reject(() => Receive(WithInt(reply, 29, -1, 8))); // compilation
        Reject(() => Receive(WithInt(reply, 37, int.MaxValue, 8))); // impossible duration
        Reject(() => Receive(WithInt(reply, reply.Length - 4, BitConverter.SingleToInt32Bits(float.PositiveInfinity))));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { KernelWire.Receive(new MemoryStream(frame), id, canceled.Token); throw new Exception("Stale IPC accepted."); }
        catch (OperationCanceledException) { }
        var big = Add(512 * 1024);
        byte[] values = new byte[big.Values[0].Bytes];
        BitConverter.GetBytes(2f).CopyTo(values, values.Length - 4);
        var large = await channel.ExecuteAsync(call with
        {
            Model = PortableRegionGraph.Compile(big, default), Region = big, Inputs = [values], TensorBytes = big.TensorBytes
        }, null, default);
        if (BitConverter.ToSingle(large.Tensors[0], values.Length - 4) != 4f) throw new InvalidDataException();
        Console.WriteLine("PASS bounded private engine framing, malformed input, cancellation, placement and 2 MiB each way.");
    }

    private static Region Add(int elements) => new([new(ScalarType.Float32, [elements])],
        [new(new TensorOperation(OperationKind.Add), [0, 0])], [1], 32L << 20);

    private static byte[] WithInt(byte[] source, int position, int value, int width = 4)
    {
        byte[] copy = [.. source];
        Span<byte> data = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(data, value);
        data[..width].CopyTo(copy.AsSpan(position));
        return copy;
    }

    private static void CheckFrame(byte[] frame, Action<byte[]> read)
    {
        read(frame);
        for (int i = 0; i < frame.Length; i++) Reject(() => read(frame[..i]));
        Reject(() => read([.. frame, 0]));
        Reject(() => read(WithInt(frame, 0, 0)));
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { return; }
        throw new Exception("Invalid engine frame accepted.");
    }
}
