using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Formats.Onnx;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    private sealed class RegionStorage(Requester client) : IRegionArtifacts
    {
        public bool IsStorage(Uri address) => client._artifacts.IsStorage(address);

        public Task<byte[]> DownloadAsync(string reference, int limit, CancellationToken cancellation) =>
            client._artifacts.DownloadGraphAsync(reference, client._token, limit, cancellation);
    }

    internal async Task<long> RunRepeatedRegionAsync(bool outputReuse, Func<Task>? switchProvider, CancellationToken ct)
    {
        var graph = new TensorRegion([new(ScalarType.Float32, [1, 1]), new(ScalarType.Float32, [1, 1])],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1])], [2], 1024);
        var file = RegionModel.Compile(graph, ct);
        string scope = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));
        long tensor = NumpyHeader.Create("<f4", [1, 1]).Length + sizeof(float);
        long ceiling = 2 * (file.Length + 3 * tensor);
        var api = new RegionApi(_http, () => _token, new RegionStorage(this));
        var target = Personal ? RunTarget.Personal : _mixedOwner != null ? RunTarget.Mixed : RunTarget.Network;
        var offer = await api.QuoteAsync(target, new(2, ceiling, 180, scope) { MaxOperations = 2 }, ct);
        if (offer.Quote.RegionReuseVersion != RegionSourceDigests.Version || !offer.Quote.ReuseSources)
            throw new InvalidDataException("Missing source reuse negotiation.");
        decimal maximum = decimal.Parse(offer.Quote.MaximumUsd, System.Globalization.CultureInfo.InvariantCulture);
        RegionProgress progress = default;
        var (sent, writes) = (_transport.Sent, _transport.Writes);
        await using (var session = offer.Accept(scope, target, maximum, 2, value => progress = value, ct))
        {
            var input = BitConverter.GetBytes(2f);
            for (int step = 0; step < 2; step++)
            {
                var result = session.Execute(graph, [input, BitConverter.GetBytes(3f)], session.Policy, ct);
                var expected = step == 0 ? 6f : outputReuse ? 18f : 21f;
                if (result.Tensors.Single() is not { Length: 4 } output || BitConverter.ToSingle(output) != expected)
                    throw new InvalidDataException("A repeated region returned a stale result.");
                input = outputReuse ? output : BitConverter.GetBytes(7f);
                if (step == 0 && switchProvider != null) await switchProvider();
            }
        }
        if (progress is not { Calls: 2, Operations: 2 } || progress.ReservedBytes != ceiling ||
            progress.EstimatedCost > maximum)
            throw new InvalidDataException("Reuse bypassed a region session limit.");
        Console.WriteLine($"PASS region results 6 and {(outputReuse ? 18 : 21)}, full {ceiling} byte reservation and price ceiling.");
        // The provider independently checks its downloads. The second input is either
        // fresh or the verified result of the preceding physical task.
        var bytes = file.Length + (outputReuse ? 2 : 3) * tensor;
        if (_transport.Sent - sent != bytes || _transport.Writes - writes != (outputReuse ? 3 : 4))
            throw new InvalidDataException("A repeated region transferred a verified source twice.");
        Console.WriteLine($"PASS region requester uploaded {bytes} bytes in {(outputReuse ? "three" : "four")} writes over two tasks.");
        var wallet = await SummaryAsync(ct);
        int debits = target == RunTarget.Network ? 2 : target == RunTarget.Mixed && switchProvider != null ? 1 : 0;
        if (wallet.ReservedUsd != 0 || wallet.TotalDebits != progress.EstimatedCost ||
            wallet.LedgerEntries.Count != debits || wallet.TotalCredits != 0 ||
            wallet.Balance != (Personal ? 0m : OpeningBalance) - wallet.TotalDebits)
            throw new InvalidDataException("Reused sources changed the destination or left a hold.");
        Console.WriteLine($"PASS region reuse {target}, {debits} external debits and no open hold.");
        if (outputReuse)
            Console.WriteLine($"PASS region output reuse {target}, no extra upload and full transfer ceiling.");
        return bytes;
    }

    // The branch model has a real data dependency between its two regions. The
    // independent job has its own authorization, call limit, uploads and receipt.
    internal async Task RunIndependentRegionAsync(CancellationToken ct)
    {
        var api = new RegionApi(_http, () => _token, new RegionStorage(this));
        string scope = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("K1-FP32-negation"u8));
        var offer = await api.QuoteAsync(RunTarget.Mixed, new(1, 4096, 90, scope) { MaxOperations = 1 }, ct);
        decimal maximum = decimal.Parse(offer.Quote.MaximumUsd, System.Globalization.CultureInfo.InvariantCulture);
        RegionProgress progress = default;
        await using var session = offer.Accept(scope, RunTarget.Mixed, maximum, 1, value => progress = value, ct);
        var graph = new TensorRegion([new(ScalarType.Float32, [1])],
            [new(new TensorOperation(OperationKind.Neg), [0])], [1], 256);
        var result = session.Execute(graph, [BitConverter.GetBytes(2f)], session.Policy, ct);
        if (result.Tensors.Single() is not { Length: 4 } output || BitConverter.ToSingle(output) != -2 ||
            progress is not { Calls: 1, Operations: 1, ReservedBytes: > 0 and <= 4096 } || progress.EstimatedCost > maximum)
            throw new InvalidDataException("Independent region result or ceiling mismatch.");
    }

    internal static int BranchCalls(bool gradients, bool eager) =>
        eager ? (gradients ? 14 : 5) : (gradients ? 3 : 2);

    internal async Task RunDelegatedAsync(string fixture, bool gradients, CancellationToken ct, bool eager = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var api = new RegionApi(_http, () => _token, new RegionStorage(this));
        var target = Personal ? RunTarget.Personal : _mixedOwner != null ? RunTarget.Mixed : RunTarget.Network;
        var model = DelegationFixture.ReadFixture("ReviewedFixture", "BRANCH", DelegationFixture.Digest);
        int calls = BranchCalls(gradients, eager);
        var limits = new RegionQuoteRequest(calls, 1 << 20, 360, DelegationFixture.Digest)
            { TrainingPhases = gradients, MaxOperations = gradients ? 32 : 5 };
        var offer = await api.QuoteAsync(target, limits, ct);
        decimal maximum = decimal.Parse(offer.Quote.MaximumUsd, System.Globalization.CultureInfo.InvariantCulture);
        var observed = new List<RegionProgress>();
        await using var session = offer.Accept(limits.ScopeSha256, target, maximum, offer.Quote.MaxOperations, p =>
        {
            if (p.Operations == 0 || observed.Count != 0 && p.Operations == observed[^1].Operations) return;
            observed.Add(p);
            Console.WriteLine($"Verified region {p.Calls}, {p.Operations} operations, {p.ReservedBytes} bytes.");
        }, ct);
        var executor = new FxRegionExecutor(session, session.Policy, 1 << 20, gradients);
        await DelegationFixture.Run(Path.GetFullPath(fixture), model, DelegationFixture.Digest, gradients, executor, calls, ct, eager);
        bool validSequence = eager
            ? observed.Select((entry, i) => entry.Calls == i + 1 && entry.Operations == i + 1).All(valid => valid)
            : observed is [{ Calls: 1, Operations: 2 }, { Calls: 2, Operations: 5 }, ..] &&
                (!gradients || observed[^1] is { Calls: 3, Operations: > 5 });
        if (observed.Count != calls || !validSequence || observed[^1].EstimatedCost > maximum)
            throw new InvalidDataException("Worker results do not match the authorized region plan.");
        Console.WriteLine($"PASS delegated Python branch with {calls} calls via {target}, outputs and transfer ceilings verified.");
    }
}
