using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>A synchronous exchange inside a single inference scope. No tensor,
/// Torch disposal scope or random state is shared between the two workers.</summary>
internal sealed class GuidanceExchange
{
    private readonly IMessageChannel _channel;
    private readonly GuidanceWire _wire;
    private readonly CancellationToken _ct;
    private readonly PipelineGuidance _profile;
    private readonly long[] _latent;
    private readonly long[] _prompt;
    private int _next;
    private bool _ready;
    private bool _hasPrompt;
    internal bool Negative { get; }

    private GuidanceExchange(PipelineGuidance p, GuidanceSeat seat, IMessageChannel channel,
        long maximum, CancellationToken ct)
    {
        _wire = new(p, seat.Scope, maximum);
        _channel = channel;
        _ct = ct;
        _profile = p;
        _latent = p.TemporalFirst ? [1L, p.Frames, p.Channels, p.Height, p.Width] :
            [1L, p.Channels, p.Frames, p.Height, p.Width];
        _prompt = [1L, p.TextLength, p.TextWidth];
        _next = p.First;
        Negative = seat.Negative;
    }

    internal static GuidanceExchange? Bind(StageContext stage, IMessageChannel? channel)
    {
        var request = stage.Parameters;
        var partition = request.Partition;
        var seat = request.GuidanceSeat;
        var p = partition?.Stages[partition.Index].Guidance;
        if (seat == null && p == null && channel == null) return null;
        if (partition == null || request.Pipeline.Runtime != PipelineBundle.ComponentRuntime ||
            stage.First || stage.Last || stage.Section != null || partition.MaxWindows != 1 ||
            partition.Join != null || partition.Window != null || request.Passage != null || request.Assembly != null ||
            p == null || seat == null || p.Block != stage.Start || p.Steps != stage.Limits.DiffusionSteps ||
            stage.End != stage.Start + 1 || seat.Negative && (request.Inputs.Count != 0 || partition.Input != null ||
                request.Pipeline.Inputs.Length != 0 || stage.Limits.DiffusionSeed != null))
            throw new InvalidDataException("A guidance pair requires an isolated, bounded prediction interval.");
        if (channel == null) throw new GuidanceTransportException();
        return new(p, seat, channel, (long)stage.Limits.MaxActivationMiB << 20, stage.Cancellation);
    }

    internal void Begin(PipelineGuidance expected)
    {
        if (_ready || _next != _profile.First || _profile != (expected with { Required = _profile.Required }))
            throw new InvalidDataException("Guidance profile differs from local weights or schedule.");
        Send(MessageKind.Ready, Negative ? 1 : 0);
        Receive(MessageKind.Ready, Negative ? 0 : 1);
        _ready = true;
    }

    internal Tensor Prompt(Tensor conditioning)
    {
        if (!_ready || _hasPrompt || Negative || _next != _profile.First)
            throw new InvalidDataException("Unexpected guidance prompt.");
        Send(MessageKind.Begin, 0, conditioning.narrow(0, 0, 1));
        _hasPrompt = true;
        return conditioning.narrow(0, 1, 1);
    }

    internal Tensor Predict(Tensor latent, int clock, Func<Tensor> positive)
    {
        if (!_ready || !_hasPrompt || Negative || _next >= _profile.End)
            throw new InvalidDataException("Unexpected positive prediction.");
        using var step = NewDisposeScope();
        Send(MessageKind.Execute, clock, latent);
        var prediction = positive();
        var negative = Read(MessageKind.Result, clock);
        if (!prediction.shape.AsSpan().SequenceEqual(_latent))
            throw new InvalidDataException("Incompatible positive prediction.");
        ++_next;
        return Combine(prediction, negative, _profile.Scale).MoveToOuterDisposeScope();
    }

    internal void Serve(Func<int, int> clock, Func<Tensor, int, Tensor, Tensor> negative)
    {
        if (!_ready || !Negative || _next != _profile.First)
            throw new InvalidDataException("Unexpected negative prediction.");
        using var prompt = Read(MessageKind.Begin, 0);
        for (; _next < _profile.End; ++_next)
        {
            using var step = NewDisposeScope();
            int tick = clock(_next);
            var latent = Read(MessageKind.Execute, tick);
            var prediction = negative(latent, tick, prompt);
            Send(MessageKind.Result, tick, prediction);
        }
    }

    internal void Complete()
    {
        if (!_ready || _next != _profile.End)
            throw new InvalidDataException("Incomplete guidance session.");
        if (Negative)
        {
            Receive(MessageKind.Finish, 0);
            Send(MessageKind.Completed, 0);
        }
        else
        {
            Send(MessageKind.Finish, 0);
            Receive(MessageKind.Completed, 0);
        }
        _ready = false;
    }

    internal static Tensor Combine(Tensor positive, Tensor negative, double scale) =>
        negative + (positive - negative) * scale;

    private void Write(MessageKind kind, ReadOnlyMemory<byte> data)
    {
        _ct.ThrowIfCancellationRequested();
        _channel.SendAsync(kind, data, _ct).AsTask().GetAwaiter().GetResult();
    }

    private Message ReadFrame(int maximum)
    {
        _ct.ThrowIfCancellationRequested();
        return _channel.ReceiveAsync(maximum, _ct).AsTask().GetAwaiter().GetResult();
    }

    private void Send(MessageKind kind, int clock, Tensor? value = null)
    {
        byte[] header = _wire.Header(kind, _next, clock);
        if (value is null)
        {
            Write(kind, header);
            return;
        }
        ValidateShape(value, kind);
        using var scope = NewDisposeScope();
        var data = value.contiguous().bytes;
        CheckValues(data, kind);
        Write(kind, header);
        while (!data.IsEmpty)
        {
            int length = Math.Min(GuidanceWire.FrameBytes, data.Length);
            Write(MessageKind.Block, data[..length].ToArray());
            data = data[length..];
        }
    }

    private void Receive(MessageKind kind, int clock) =>
        _wire.Check(ReadFrame(GuidanceWire.HeaderBytes), kind, _next, clock);

    private Tensor Read(MessageKind kind, int clock)
    {
        Receive(kind, clock);
        var value = CpuStorage.Parameter(Shape(kind), ScalarType.Float32, CPU);
        var data = value.bytes;
        for (int offset = 0; offset < data.Length;)
        {
            int size = Math.Min(GuidanceWire.FrameBytes, data.Length - offset);
            GuidanceWire.Chunk(ReadFrame(size), size).Span.CopyTo(data[offset..]);
            offset += size;
        }
        CheckValues(data, kind);
        return value;
    }

    private long[] Shape(MessageKind kind) => kind == MessageKind.Begin ? _prompt : _latent;

    private void ValidateShape(Tensor value, MessageKind kind)
    {
        if (value.dtype != ScalarType.Float32 || !value.shape.AsSpan().SequenceEqual(Shape(kind)))
            throw new InvalidDataException("Unexpected guidance tensor dimensions or precision.");
    }

    private void CheckValues(ReadOnlySpan<byte> data, MessageKind kind)
    {
        if (data.Length != _wire.BodyBytes(kind) || !ActivationStream.Finite(MemoryMarshal.Cast<byte, float>(data)))
            throw new InvalidDataException("Mismatched or non-finite guidance tensor.");
    }
}

internal sealed class GuidanceTransportException : NotSupportedException
{
    internal GuidanceTransportException() : base("The requested two-worker guidance transport is unavailable.") { }
}
