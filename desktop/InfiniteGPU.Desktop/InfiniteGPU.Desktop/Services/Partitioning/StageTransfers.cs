using System;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>The input cap applies to each raw side of a stage and each IGT
/// with its header. The model cap also applies to the SGD contribution file.</summary>
internal readonly record struct StageLimits
{
    internal static StageLimits Default => new(StagePorts.MaximumBytes, StagePorts.MaximumBytes);

    internal static StageLimits Resolve(int inputMiB, int artifactMiB, int? serverBytes) =>
        new(Math.Min(StagePorts.Bytes(inputMiB), serverBytes ?? StagePorts.MaximumBytes),
            StagePorts.Bytes(artifactMiB));

    internal StageLimits(int tensorBytes, int artifactBytes)
    {
        if (tensorBytes is < 1 or > StagePorts.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(tensorBytes));
        if (artifactBytes is < 1 or > StagePorts.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(artifactBytes));
        TensorBytes = tensorBytes;
        ArtifactBytes = artifactBytes;
    }

    internal int TensorBytes { get; }
    internal int ArtifactBytes { get; }
    internal int ContributionBytes => Math.Min(TensorBytes, ArtifactBytes);
}

/// <summary>Classify each possible boundary once. A moving cut can expose a
/// large activation or a private name, then consume it again in the same PC.</summary>
internal sealed class StageTransfers
{
    private const int InvalidName = -2, InvalidMessage = -1;
    private readonly int[] _receipts;
    private readonly int _tensorBytes;
    private int _invalidNames, _invalidMessages;
    private long _messageBytes;
    internal int Incoming { get; private set; }

    internal StageTransfers(OnnxGraph graph, StageLimits limits)
    {
        _tensorBytes = limits.TensorBytes;
        _receipts = new int[graph.ValueCount];
        foreach (var edge in graph.Values)
        {
            if (edge.Producer == TensorEdge.Weight && !edge.PublicOutput) continue;
            int receipt = TensorFileResult.ActivationBytes(edge.Name);
            _receipts[edge.Id] = receipt < 0 && !ArtifactReference.ValidName(edge.Name) ? InvalidName :
                edge.Bytes > limits.TensorBytes - TensorCodec.HeaderBytes(edge.Layout.Dimensions.Length)
                    ? InvalidMessage : receipt;
        }
    }

    internal void Reset()
    {
        Incoming = _invalidNames = _invalidMessages = 0;
        _messageBytes = 0;
    }

    internal void Feed(int id, int delta)
    {
        Incoming += delta;
        if (_receipts[id] == InvalidName) _invalidNames += delta;
    }

    internal void Output(int id, int delta)
    {
        int size = _receipts[id];
        if (size == InvalidName) _invalidNames += delta;
        else if (size == InvalidMessage) _invalidMessages += delta;
        else _messageBytes += size * delta;
    }

    internal bool FitsInputs(long feeds) => Incoming <= StagePorts.MaximumCount && feeds <= _tensorBytes;

    internal bool Fits(long feeds, int outgoing, long outputs, bool sendActivations) =>
        FitsInputs(feeds) && outgoing <= StagePorts.MaximumCount && outputs <= _tensorBytes && _invalidNames == 0 &&
        (!sendActivations || _invalidMessages == 0 && _messageBytes <= TensorFileResult.OutputBudget);
}
