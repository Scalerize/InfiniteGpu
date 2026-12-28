using InfiniteGPU.Compute.Execution;
using System.Diagnostics;

namespace InfiniteGPU.Compute.Transport;

public sealed class RemoteStage(StageDefinition definition, IMessageChannel channel, int messageLimit, bool lossless = false,
    SemaphoreSlim? order = null) : IDecoderStage
{
    private readonly SemaphoreSlim _gate = order ?? new(1, 1);
    private bool _disconnected;
    private readonly LinkStatistics _timing = new();
    public LinkSample Statistics => _timing.Read();
    public StageDefinition Definition => definition;
    public DecoderTrainingProfile TrainingProfile { get; } = DecoderTrainingProfile.Cpu(definition);
    public long SentBytes => channel.SentBytes;
    public long ReceivedBytes => channel.ReceivedBytes;

    public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken)
    {
        if (definition.Workload.Training) TrainingProfile.Require(request.Op);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disconnected) throw new EndOfStreamException("Peer is disconnected.");
            long start = Stopwatch.GetTimestamp();
            int sent = await DecoderCodec.SendRequestAsync(channel, request, !lossless && definition.Workload.WeightBytes == 2, cancellationToken);
            var incoming = await channel.ReceiveAsync(messageLimit, cancellationToken);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            incoming.Ensure(MessageKind.Result);
            var reply = DecoderCodec.ReadReply(incoming.Body, out var work, messageLimit);
            _timing.Observe(sent + incoming.Body.Length, elapsed, work);
            return reply;
        }
        catch
        {
            // Ordered RPC cannot resume at a new call after a partial frame or a missing reply.
            _disconnected = true;
            throw;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!_disconnected) await channel.SendAsync(MessageKind.Finish, default, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.WebSockets.WebSocketException) { }
        finally
        {
            _disconnected = true;
            _gate.Release();
            await channel.DisposeAsync();
        }
    }
}
