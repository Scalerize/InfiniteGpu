using System.Globalization;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    internal async Task RunWideRegionsAsync(CancellationToken ct)
    {
        // The 128th output is both a terminal result and an input to the next physical call.
        // The repeated input and that boundary output must be granted by reference.
        var scalar = new TensorSpec(ScalarType.Float32, [1]);
        var add = new TensorOperation(OperationKind.Add);
        const int outputs = RegionSourceDigests.MaximumPorts + 1;
        var forward = new Region([scalar],
            Enumerable.Range(0, outputs).Select(i => new RegionStep(add, [i, 0])).ToArray(),
            Enumerable.Range(1, outputs).Reverse().ToArray(), 4096) { Phase = RegionPhase.Forward };
        var backward = new Region([scalar], [new(new TensorOperation(OperationKind.Neg), [0])], [1], 256)
            { Phase = RegionPhase.Backward };
        var target = Personal ? RunTarget.Personal : _mixedOwner != null ? RunTarget.Mixed : RunTarget.Network;
        var scope = Convert.ToHexStringLower(SHA256.HashData(RegionModel.Compile(forward, ct)));
        var api = new RegionApi(_http, () => _token, new RegionStorage(this));
        var limits = new RegionQuoteRequest(3, 1 << 20, 360, scope)
            { TrainingPhases = true, MaxOperations = outputs + 1 };
        var offer = await api.QuoteAsync(target, limits, ct);
        decimal maximum = decimal.Parse(offer.Quote.MaximumUsd, CultureInfo.InvariantCulture);
        var progress = new List<RegionProgress>();
        long before = _transport.Writes;
        await using (var session = offer.Accept(scope, target, maximum, outputs + 1, Observe, ct))
        {
            var result = session.Execute(forward, [BitConverter.GetBytes(2f)], session.Policy, ct);
            if (result.Tensors.Length != outputs) throw new InvalidDataException("Missing physical region output.");
            for (int i = 0; i < outputs; ++i)
                if (BitConverter.ToSingle(result.Tensors[i]) != 2 * (outputs - i + 1))
                    throw new InvalidDataException("An output changed across region boundaries.");
            var reply = session.Execute(backward, [result.Tensors[0]], session.Policy, ct);
            if (BitConverter.ToSingle(reply.Tensors.Single()) != -2 * (outputs + 1))
                throw new InvalidDataException("The backward grant consumed the wrong value.");
        }
        _grants.VerifyWideRegions();
        if (_transport.Writes - before != 5)
            throw new InvalidDataException("Expected three graphs and exactly two non-reused input uploads.");
        if (progress is not [{ Calls: 1, Operations: 128 }, { Calls: 2, Operations: 129 }, { Calls: 3, Operations: 130 }])
            throw new InvalidDataException("Incorrect operation accounting for a wide region.");
        var wallet = await SummaryAsync(ct);
        if (wallet.ReservedUsd != 0 || wallet.TotalDebits != progress[^1].EstimatedCost ||
            target == RunTarget.Network && wallet.LedgerEntries.Count != 3 ||
            target == RunTarget.Personal && wallet.LedgerEntries.Count != 0)
            throw new InvalidDataException("An extra charge or hold survived the wide region.");
        Console.WriteLine($"PASS region wide {target}, 129 outputs in order, two forward grants and one backward grant.");
        Console.WriteLine("PASS region wide, five uploads, verified predecessor, separate phase, exact operation budget and closed hold.");

        void Observe(RegionProgress update)
        {
            // Polling can observe the hold before the next completion. Check both snapshots
            // against the quote but count the operations only once per completed grant.
            if (update.EstimatedCost > maximum || update.ReservedBytes > limits.MaxTransferBytes)
                throw new InvalidDataException("A reservation or settlement exceeded the approved budget.");
            if (update.Calls == progress.Count && update.Operations == (progress.Count == 0 ? 0 : progress[^1].Operations))
                return;
            progress.Add(update);
        }
    }
}
