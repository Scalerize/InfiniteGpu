using System.Text.Json;
using System.Threading.Channels;
using System.IO.Pipelines;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;

internal static partial class DenoisingChecks
{
    private static async Task CheckGuidanceProtocolAsync(CancellationToken ct)
    {
        var scope = Guid.NewGuid();
        var profile = new PipelineGuidance(1, 2, 4, 1, 3, 16, 5, 6, 8, false, false, 12, 16, 5);
        var wire = new GuidanceWire(profile, scope, MiB);
        long total = GuidanceWire.Validate(profile, MiB);
        Reject(() => GuidanceWire.Validate(profile, total - 1));
        Reject(() => GuidanceWire.Validate(profile with { Channels = 1 << 20 }, MiB));
        Reject(() => GuidanceWire.Validate(profile with { Scale = double.NaN }, MiB));
        Reject(() => GuidanceWire.Validate(profile with { First = 3 }, MiB));
        Reject(() => GuidanceWire.Validate(profile with { Version = 0 }, MiB));
        Reject(() => new GuidanceWire(profile, Guid.Empty, MiB));
        Reject(() => new PipelinePartition([new(0, 2, 1, 1),
            new PipelineStage(2, 2, 1, 1) { Guidance = profile }, new(4, 1, 1, 1)]).ValidateStages());
        var stage = new PipelineStage(2, 1, 1, 1) { Guidance = profile with { Required = true } };
        var job = new PipelineJob("mock/repository", "revision", "text-to-video", 1, [], [], 1, "test");
        var plan = new PipelinePartition([new(0, 2, 1, 1), stage, new(3, 1, 1, 1)], 1);
        var parameters = new PipelineParameters(job, [], plan) { GuidanceSeat = new(scope, false) };
        Reject(() => parameters.SerialGuidance());
        var json = JsonSerializer.Serialize(parameters, JsonSerializerOptions.Web);
        var unassigned = parameters with { GuidanceSeat = null };
        unassigned.Inputs["guidanceSeat"] = JsonSerializer.SerializeToElement(new { scope });
        if (!json.StartsWith(GuidanceSeat.Marker, StringComparison.Ordinal) ||
            JsonSerializer.Serialize(unassigned, JsonSerializerOptions.Web)
                .StartsWith(GuidanceSeat.Marker, StringComparison.Ordinal))
            throw new InvalidDataException("A user field can masquerade as an assignment.");
        var message = new Message(MessageKind.Execute, wire.Header(MessageKind.Execute, 1, 720));
        Reject(() => new GuidanceWire(profile, Guid.NewGuid(), MiB).Check(message, MessageKind.Execute, 1, 720));
        Reject(() => wire.Check(message, MessageKind.Execute, 1, 660));
        Reject(() => wire.Check(message, MessageKind.Execute, 2, 720));
        Reject(() => wire.Check(message, MessageKind.Result, 1, 720));
        Reject(() => GuidanceWire.Chunk(new(MessageKind.Block, new byte[7]), 8));
        using var session = new GuidanceLoop();
        using var remote = new GuidanceLoop();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = wire.BridgeAsync(false, session.Host, remote.Host, cancel.Token);
        cancel.Cancel();
        try
        {
            await pending;
            throw new InvalidDataException("A missing worker ignored cancellation.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        try
        {
            await wire.BridgeAsync(false, session.Host, remote.Host, ct, () => false);
            throw new InvalidOperationException("Guidance started without consent.");
        }
        catch (InvalidDataException) { }
        using var rejected = new GuidanceNetwork();
        await rejected.Worker.SendAsync(MessageKind.Execute, Guid.NewGuid().ToByteArray(), ct);
        bool exposed = false;
        try
        {
            await wire.ConfirmAsync(rejected.Host, (_, _) => Task.FromResult(exposed = true), ct);
            throw new InvalidOperationException("A different pair's receipt was accepted.");
        }
        catch (InvalidDataException) when (!exposed) { }
        await FragmentedGuidanceAsync(ct);
        Console.WriteLine("PASS guidance budget, missing peer, cancellation, wrong role, version, clock, size and session.");

        static void Reject(Action operation)
        {
            try { operation(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("An invalid guidance message was accepted.");
        }
    }

    private static async Task FragmentedGuidanceAsync(CancellationToken ct)
    {
        var profile = new PipelineGuidance(1, 2, 1, 0, 1, 16, 5, 24, 24, false, false, 512, 96, 4);
        var receipt = Guid.NewGuid();
        var wire = new GuidanceWire(profile, GuidanceSeat.Session(receipt), MiB);
        using var root = new GuidanceLoop();
        using var peer = new GuidanceLoop();
        using var network = new GuidanceNetwork();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await Task.WhenAll(wire.BridgeAsync(false, root.Host, network.Worker, token),
            wire.BridgeAsync(true, peer.Host, network.Host, token), Run(root.Worker, false), Run(peer.Worker, true));
        await Task.WhenAll(wire.ConfirmAsync(network.Host, (value, _) => Task.FromResult(value == receipt), token),
            wire.SealAsync(network.Worker, receipt, token));
        long packets = 10 + GuidanceWire.Fragments(profile) + GuidanceWire.Acknowledgements(profile);
        if (network.Host.SentBytes + network.Host.ReceivedBytes != GuidanceWire.Validate(profile, MiB) + packets)
            throw new InvalidDataException("A direct transfer exceeded its declared frame budget.");

        async Task Run(GuidancePipe pipe, bool negative)
        {
            await pipe.SendAsync(MessageKind.Ready, wire.Header(MessageKind.Ready, 0, negative ? 1 : 0), token);
            wire.Check(await pipe.ReceiveAsync(GuidanceWire.HeaderBytes, token), MessageKind.Ready, 0, negative ? 0 : 1);
            await SendOrCheck(MessageKind.Begin, 0, 0, false);
            await SendOrCheck(MessageKind.Execute, 0, 780, false);
            await SendOrCheck(MessageKind.Result, 0, 780, true);
            await SendOrCheck(MessageKind.Finish, 1, 0, false);
            await SendOrCheck(MessageKind.Completed, 1, 0, true);

            async Task SendOrCheck(MessageKind kind, int step, int clock, bool reply)
            {
                bool source = negative == reply;
                if (source) await pipe.SendAsync(kind, wire.Header(kind, step, clock), token);
                else wire.Check(await pipe.ReceiveAsync(GuidanceWire.HeaderBytes, token), kind, step, clock);
                int remain = wire.BodyBytes(kind);
                byte ordinal = (byte)kind;
                while (remain > 0)
                {
                    int size = Math.Min(remain, GuidanceWire.FrameBytes);
                    if (source)
                    {
                        byte[] payload = new byte[size];
                        Array.Fill(payload, ordinal);
                        await pipe.SendAsync(MessageKind.Block, payload, token);
                    }
                    else
                    {
                        var frame = GuidanceWire.Chunk(await pipe.ReceiveAsync(size, token), size);
                        if (frame.Span.ContainsAnyExcept(ordinal))
                            throw new InvalidDataException("A guidance fragment arrived in the wrong order.");
                    }
                    remain -= size;
                    ++ordinal;
                }
            }
        }
    }

    // Match DirectChannel's two in-flight records and permitted directions.
    // AppContainer control tags can never be placed on this channel.
    private sealed class GuidanceNetwork : IDisposable
    {
        private readonly Channel<Message> _leader = Channel.CreateBounded<Message>(2);
        private readonly Channel<Message> _helper = Channel.CreateBounded<Message>(2);
        internal IMessageChannel Host { get; }
        internal IMessageChannel Worker { get; }

        internal GuidanceNetwork()
        {
            Host = new Endpoint(_helper.Reader, _leader.Writer);
            Worker = new Endpoint(_leader.Reader, _helper.Writer);
        }

        public void Dispose()
        {
            _leader.Writer.TryComplete();
            _helper.Writer.TryComplete();
        }

        private sealed class Endpoint(ChannelReader<Message> input, ChannelWriter<Message> output) : IMessageChannel
        {
            public long SentBytes { get; private set; }
            public long ReceivedBytes { get; private set; }

            public ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> body, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                if (kind is not (MessageKind.Execute or MessageKind.Result or MessageKind.Finish) ||
                    (kind == MessageKind.Finish) != body.IsEmpty || body.Length > GuidanceWire.FrameBytes ||
                    !output.TryWrite(new(kind, body.ToArray())))
                    throw new InvalidDataException("Invalid direct frame or credit exceeded.");
                SentBytes += 1 + body.Length;
                return ValueTask.CompletedTask;
            }

            public async ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
            {
                var message = await input.ReadAsync(ct);
                if (message.Body.Length > maxBytes) throw new InvalidDataException("Invalid direct length.");
                ReceivedBytes += 1 + message.Body.Length;
                return message;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // One pipe per direction, with the same bounded back pressure as the host.
    private sealed class GuidanceLoop : IDisposable
    {
        private readonly Pipe _out = Connect();
        private readonly Pipe _in = Connect();
        internal GuidancePipe Host { get; }
        internal GuidancePipe Worker { get; }

        internal GuidanceLoop()
        {
            Host = new(_out.Reader.AsStream(leaveOpen: true), _in.Writer.AsStream(leaveOpen: true));
            Worker = new(_in.Reader.AsStream(leaveOpen: true), _out.Writer.AsStream(leaveOpen: true));
        }

        private static Pipe Connect() => new(new PipeOptions(pauseWriterThreshold: GuidanceWire.FrameBytes * 2,
            resumeWriterThreshold: GuidanceWire.FrameBytes, useSynchronizationContext: false));

        public void Dispose()
        {
            _in.Writer.Complete();
            _out.Writer.Complete();
            _in.Reader.Complete();
            _out.Reader.Complete();
        }
    }
}
