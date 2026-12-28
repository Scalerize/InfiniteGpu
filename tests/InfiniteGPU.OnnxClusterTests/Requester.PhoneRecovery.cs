using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Finance.Models;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.DispatchTests;
using InfiniteGPU.Runtime.Delegation;
using Microsoft.EntityFrameworkCore;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    private sealed record PhoneLease(Guid Id, Guid Device, Guid Job, string Provider,
        DateTime Acquired, DateTime? Released, Guid? ReplacedBy);

    private static readonly Func<AppDbContext, string, string, IAsyncEnumerable<Guid?>> ReadPhoneBudget =
        EF.CompileAsyncQuery((AppDbContext db, string owner, string scope) =>
            db.RegionSessions.Where(s => s.UserId == owner && s.ScopeSha256 == scope && s.MaxCalls == 1 &&
                s.Sequence == 1 && s.RemainingOperations == 0 && s.ReservedUsd == 0 && s.ClosedAtUtc != null)
                .Select(s => s.LastTaskId));

    // The application view correctly hides superseded subtasks. Only this read of the single
    // synthetic task in its private catalog includes the first (superseded) lease.
    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<PhoneLease>> ReadPhoneAttempts =
        EF.CompileAsyncQuery((AppDbContext db, Guid taskId) =>
            db.ExecutionLeases.IgnoreQueryFilters().Where(l => l.Subtask.TaskId == taskId)
                .OrderBy(l => l.AcquiredAtUtc).ThenBy(l => l.Id)
                .Select(l => new PhoneLease(l.Id, l.DeviceId, l.SubtaskId, l.ProviderUserId, l.AcquiredAtUtc,
                    l.ReleasedAtUtc, l.Subtask.ReplacedById)));

    internal async Task RunPhoneRecoveryAsync(int storagePort, DbContextOptions<AppDbContext> options, string owner, string[] users,
        Func<string, string> token, CancellationToken ct)
    {
        var graph = new Region([new(ScalarType.Float32, [4])],
            [new(new DataSelection(OperationKind.NonZero), [0])], [1], 4096);
        string scope = Convert.ToHexStringLower(SHA256.HashData(PortableRegionGraph.Compile(graph, ct)));
        var api = new RegionApi(_http, () => _token, new RegionStorage(this));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(110));
        var input = MemoryMarshal.AsBytes(new float[] { 0, 7, 0, 21 }.AsSpan()).ToArray();
        var first = new PhoneParticipant(_http.BaseAddress!, storagePort, users[0], token(users[0]), interrupt: true);
        PhoneParticipant replacement;
        RegionProgress progress = default;
        await using (await first.ConnectAsync(lifetime.Token))
        {
            var offer = await api.QuoteAsync(RunTarget.Network, new(1, 4096, 125, scope) { MaxOperations = 1 }, ct);
            decimal maximum = decimal.Parse(offer.Quote.MaximumUsd, CultureInfo.InvariantCulture);
            await using var session = offer.Accept(scope, RunTarget.Network, maximum, 1, p => progress = p, ct);
            // Submit once. Only the server can replace the interrupted lease.
            var result = Task.Run(() => session.Execute(graph, [input], session.Policy, lifetime.Token), lifetime.Token);
            try
            {
                await first.WaitForLossAsync(result, lifetime.Token);
                replacement = new PhoneParticipant(_http.BaseAddress!, storagePort, users[1], token(users[1]), interrupt: false);
                await using var active = await replacement.ConnectAsync(lifetime.Token);
                var actual = await result;
                await replacement.WaitForReceiptAsync(lifetime.Token);
                if (actual.OutputDimensions is not [[1, 2]] ||
                    actual.Tensors is not [{ Length: 16 } bytes] ||
                    !MemoryMarshal.Cast<byte, long>(bytes.AsSpan()).SequenceEqual([1L, 3L]) ||
                    progress is not { Calls: 1, Operations: 1 } || progress.EstimatedCost > maximum)
                    throw new InvalidDataException("A repeated region lost its variable extent, result or operation budget.");
            }
            finally
            {
                await lifetime.CancelAsync();
                await ((Task)result).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        if (first.Storage.Reads != 2 || first.Storage.Writes != 0 ||
            replacement.Storage.Reads != 2 || replacement.Storage.Writes != 1 ||
            replacement.Storage.Sent != PortableRegionGraph.Header(graph.Values[graph.Outputs.Single()], [1, 2]).Length + 16)
            throw new InvalidDataException("Expected two source downloads per phone and one exact-length upload.");
        var trace = new SqlTrace();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(trace).Options);
        if (await ReadPhoneBudget(db, owner, scope).ToArrayAsync(ct) is not [Guid task] || trace.Statements.Length != 1)
            throw new InvalidDataException("Expected one closed budget with one call, one operation and no hold.");
        var leases = await ReadPhoneAttempts(db, task).ToArrayAsync(ct);
        if (leases is not [var failed, var winner] || failed.Id == winner.Id || failed.Device == winner.Device ||
            failed.ReplacedBy != winner.Job || winner.ReplacedBy != null ||
            failed.Provider != users[0] || winner.Provider != users[1] ||
            failed.Released == null || winner.Released == null || failed.Released > winner.Acquired ||
            trace.Statements.Length != 2 ||
            await ReadLeases(db, task).ToArrayAsync(ct) is not [var visible] || visible.SubtaskId != winner.Job ||
            trace.Statements.Length != 3)
            throw new InvalidDataException("A phone lease was not exclusively reassigned to the other provider.");
        Console.WriteLine("PASS SQL audit: one command each for budget, two historical leases and one visible lease.");
        var receipt = await ReceiptAsync(task, ct);
        if (receipt.Status != InfiniteGPU.Contracts.Models.TaskStatus.Completed ||
            receipt.Lines is not [var line] || line.SubtaskId != winner.Job ||
            Usd(receipt.ChargedUsd) != progress.EstimatedCost || Usd(line.ChargedUsd) != Usd(receipt.ChargedUsd) ||
            Usd(receipt.ProviderUsd) != Usd(line.ProviderUsd) || Usd(receipt.ReservedUsd) != 0)
            throw new InvalidDataException("One paid result was expected for the sole successful lease.");
        VerifyLedger(await SummaryAsync(ct), task, FinanceLedgerEntryKind.Debit, [Usd(line.ChargedUsd)]);
        VerifyLedger(await SummaryAsync(ct, token(users[0])), task, FinanceLedgerEntryKind.Credit, []);
        VerifyLedger(await SummaryAsync(ct, token(users[1])), task, FinanceLedgerEntryKind.Credit, [Usd(line.ProviderUsd)]);
        Console.WriteLine("PASS PC simulation: phone engine lost after input, two providers, one request, " +
            "NonZero [1,2] at indices 1 and 3, one upload, one paid receipt and no remaining hold.");
    }
}
