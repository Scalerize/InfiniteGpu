using System.Buffers.Binary;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Node;

namespace InfiniteGPU.LoraTests;

internal static class PhaseChannelChecks
{
    internal static async Task RunAsync(CancellationToken ct)
    {
        const MessageKind phase = MessageKind.LoadWeightPhase;
        List<int> loaded = [];
        var source = new IsolatedPhases(1024, 3, (n, _) =>
        {
            loaded.Add(n);
            return Task.CompletedTask;
        });
        foreach (var request in new[] { MessageKind.Assignment, MessageKind.Execute })
        {
            var response = request == MessageKind.Assignment ? MessageKind.Ready : MessageKind.Result;
            loaded.Clear();
            using var input = new MemoryStream([.. Frame(phase, 2), .. Frame(phase, 0), .. Frame(response, 91), .. Frame(phase, 1)]);
            using var output = new MemoryStream();
            await using var channel = new DecoderChannel(input, output, source);
            await channel.SendAsync(request, ReadOnlyMemory<byte>.Empty, ct);
            var result = await channel.ReceiveAsync(64, ct);
            if (result.Kind != response || !loaded.SequenceEqual([2, 0]) || channel.SentBytes != 23 ||
                channel.ReceivedBytes != 27 || !output.ToArray().AsSpan(5).SequenceEqual((byte[])[.. Frame(phase, 2), .. Frame(phase, 0)]))
                throw new InvalidDataException("A replacement was not acknowledged exactly once in order.");
            await RejectAsync(channel);
            if (loaded.Count != 2) throw new InvalidDataException("A completed command accepted another group.");
        }

        loaded.Clear();
        foreach (int i in new[] { -1, 3, int.MaxValue }) await InvalidAsync(source, MessageKind.Execute, Frame(phase, i));
        foreach (int length in new[] { int.MinValue, 0, 3, 5, int.MaxValue })
            await InvalidAsync(source, MessageKind.Assignment, Frame(phase, 0, length));
        foreach (var request in new[] { MessageKind.EncodeText, MessageKind.Inventory, MessageKind.GetCheckpoint })
            await InvalidAsync(source, request, Frame(phase, 0));
        await InvalidAsync(null, MessageKind.Execute, Frame(phase, 0));
        if (loaded.Count != 0) throw new InvalidDataException("A malformed request reached the source.");

        using var rejected = new MemoryStream(Frame(phase, 0));
        using var written = new MemoryStream();
        await using var abort = new DecoderChannel(rejected, written,
            new(1024, 1, (_, _) => Task.FromCanceled(new CancellationToken(true))));
        await abort.SendAsync(MessageKind.Execute, ReadOnlyMemory<byte>.Empty, ct);
        try
        {
            await abort.ReceiveAsync(64, ct);
            throw new InvalidDataException("The phase request ignored cancellation.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && written.Length == 5) { }

        foreach (var response in new[] { Frame(phase, 7), Frame(MessageKind.Result, 0), Frame(phase, 0, 1) })
        {
            using var reply = new MemoryStream(response);
            await using var client = new DecoderChannel(reply, Stream.Null);
            try { client.RequestPhase(0, ct); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("The worker accepted an invalid acknowledgement.");
        }
        Console.WriteLine("PASS isolated phase protocol, bounds, order, cancellation and acknowledgements.");

        async Task InvalidAsync(IsolatedPhases? registry, MessageKind request, byte[] raw)
        {
            using var input = new MemoryStream(raw);
            using var output = new MemoryStream();
            await using var channel = new DecoderChannel(input, output, registry);
            await channel.SendAsync(request, ReadOnlyMemory<byte>.Empty, ct);
            await RejectAsync(channel);
            if (output.Length != 5) throw new InvalidDataException("Invalid group was acknowledged.");
        }

        async Task RejectAsync(DecoderChannel channel)
        {
            try { await channel.ReceiveAsync(64, ct); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("A phase was accepted outside the plan.");
        }
    }

    private static byte[] Frame(MessageKind kind, int ordinal, int length = sizeof(int))
    {
        byte[] frame = new byte[9];
        frame[0] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5), ordinal);
        return frame;
    }
}
