using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Delegation.Domain;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Job = InfiniteGPU.Backend.Data.Entities.Task;
using Task = System.Threading.Tasks.Task;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Delegation.Infrastructure;

internal sealed partial record RegionGrant(RegionSession Session, FrozenPrice Unit, int Sequence, long MaxOutputBytes,
    RegionWorkload Workload)
{
    internal decimal AdditionalHold => Sequence == 1 ? Session.MaxCalls * Unit.Maximum : 0m;
    internal long TransferBytes { get; private set; }
    internal RegionReuseDto? Reuse { get; private set; }
    private RegionDemand? Demand { get; set; }

    internal async Task<RegionPlacement?> BindAsync(AppDbContext db, RunContext run, Job job,
        TaskResourceRequirementsDto resources, int maxInputMiB, DispatchOptions dispatch, CancellationToken ct)
    {
        if (job.UserId != Session.UserId || run.Target != Session.Target || run.KeyId != null ||
            job.Type != TaskType.Inference || Unit.RegionVersion != RegionSourceDigests.Version ||
            !RegionWorkload.AllowsPhase(Unit.TrainingPhases, Workload.Phase, Sequence) ||
            Workload.Sources == null || Workload.Reuse != null && Sources?.Reuse == null ||
            job.RequiresGpu || job.RequiresNpu || resources.OnnxPackage != null || job.RequiredVideoMemoryBytes > 0)
            throw new AdmissionException(409, "Region does not match the quote.");
        if (Sequence > Session.Sequence && (Workload.Steps <= 0 || Workload.Steps > Session.RemainingOperations))
            throw new AdmissionException(422, "Region exceeds the operation limit.");
        if (resources.SourceBytes <= 0 || resources.InputBytes > (long)maxInputMiB << 20 ||
            MaxOutputBytes <= 0 || MaxOutputBytes > (long)maxInputMiB << 20 ||
            resources.SourceBytes > Session.RemainingBytes - MaxOutputBytes)
            throw new AdmissionException(422, "Region exceeds the transfer limit.");

        TransferBytes = resources.SourceBytes + MaxOutputBytes;
        job.RegionExpiresAtUtc = Session.ExpiresAtUtc;
        job.RegionMaxOutputBytes = MaxOutputBytes;
        run.ReplayKey = $"region-{Session.Id:N}-{Sequence}";
        run.Ceiling = Unit.Maximum;
        var ram = resources.WorkloadRamBytes > 0 ? resources.WorkloadRamBytes : 1L << 30;
        var placement = await RegionPlacement.SelectAsync(db, run, job, resources, Unit.Rates, ram, TransferBytes,
            Workload, dispatch, ct);
        // Retries acquire a new lease and subtask id. Physical source paths remain immutable.
        if (!ArtifactReference.TryParse(job.OnnxModelBlobUri, out var source) || source.TaskId != job.Id ||
            !ArtifactReference.IsFor(job.OnnxModelBlobUri, job.Id, source.SubtaskId,
                TaskUploadFileType.Model, "model", "onnx"))
            throw new AdmissionException(422, "Invalid region graph source.");
        Reuse = new(RegionSourceDigests.ScopeFor(Session.Id, Workload.Phase),
            new DateTimeOffset(DateTime.SpecifyKind(Session.ExpiresAtUtc, DateTimeKind.Utc)), Workload.Sources,
            resources.SourceBytes - resources.InputBytes, resources.InputBytes, source.SubtaskId)
        {
            PreviousOutputs = Workload.Reuse is { Outputs: { } outputs } reuse
                ? new(reuse.PreviousTaskId, outputs) : null
        };
        job.RequiresGpu = placement.Gpu;
        job.RequiresNpu = placement.Npu;
        job.RequiredVideoMemoryBytes = placement.Gpu ? ram : 0;
        Demand = new(resources.KernelProfile, ram, resources.SourceBytes, resources.InputBytes, TransferBytes,
            Workload with { InputSha256 = null, Sources = null, Reuse = null });
        run.Quote = placement.Price;
        return placement;
    }

    // Called under the same owner lock and transaction as insertion of the physical ONNX task.
    // Consecutive regions share an interpreter, so they cannot execute concurrently.
    internal async Task ReserveAsync(AppDbContext db, Job job, CancellationToken ct)
    {
        if (TransferBytes <= 0 || Workload.Steps <= 0 || Sequence < 1 || Sequence > Session.MaxCalls)
            throw new AdmissionException(409, "Invalid region sequence.");
        var remaining = (Session.MaxCalls - Sequence) * Unit.Maximum;
        var eligible = db.RegionSessions.Where(s => s.Id == Session.Id && s.UserId == job.UserId &&
                s.Target == Session.Target && s.ClosedAtUtc == null && s.ExpiresAtUtc > DateTime.UtcNow &&
                s.Sequence == Sequence - 1 && s.RemainingBytes >= TransferBytes &&
                s.RemainingOperations >= Workload.Steps &&
                (s.LastTaskId == null || db.Tasks.Any(t => t.Id == s.LastTaskId && t.Status == State.Completed)));
        // Check the authorization again under the owner lock. A review can be
        // approved while storage is verifying the previous files.
        if (Workload.Reuse is { } reuse)
            eligible = eligible.Where(s => s.LastTaskId == reuse.PreviousTaskId &&
                !db.ReviewRequests.Any(r => r.UserId == job.UserId && r.Kind == ReviewKind.AccountDeletion &&
                    r.ApprovedAtUtc != null && r.ResolvedAtUtc == null));
        var changed = await eligible.ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Sequence, Sequence)
                .SetProperty(s => s.RemainingBytes, s => s.RemainingBytes - TransferBytes)
                .SetProperty(s => s.RemainingOperations, s => s.RemainingOperations - Workload.Steps)
                .SetProperty(s => s.ReservedUsd, remaining).SetProperty(s => s.LastTaskId, job.Id), ct);
        if (changed != 1) throw new AdmissionException(409, "Region session expired, closed or out of sequence.");
        if (Demand != null && job.PricingJson != null) job.PricingJson = Demand.Freeze(FrozenPrice.Restore(job.PricingJson));
    }
}

internal sealed class RegionStore(AppDbContext db, IOptions<RateCard> rates, IOptions<InferenceOptions> limits,
    IOptions<QuoteSettings> quotes, IOptions<PythonLimits> python, TimeProvider clock)
{
    private static readonly Func<AppDbContext, string, DateTime, CancellationToken, Task<int>> Outstanding =
        EF.CompileAsyncQuery((AppDbContext context, string owner, DateTime now, CancellationToken token) =>
            context.RegionSessions.TagWith("Regions.Outstanding").Count(s => s.UserId == owner && s.ExpiresAtUtc > now));

    internal static readonly Func<AppDbContext, string, RunTarget, Guid, CancellationToken, Task<RegionSession?>> Find =
        EF.CompileAsyncQuery((AppDbContext context, string owner, RunTarget target, Guid id, CancellationToken token) =>
            context.RegionSessions.TagWith("Regions.Find").AsNoTracking()
                .SingleOrDefault(s => s.UserId == owner && s.Target == target && s.Id == id));

    internal async Task<RegionQuoteDto> QuoteAsync(string owner, RunContext run, RegionQuoteRequest request, CancellationToken ct)
    {
        var options = limits.Value;
        if (run.KeyId != null) throw new AdmissionException(403, "Use a signed-in session.");
        var calls = request.MaxCalls ?? python.Value.MaxCalls;
        var operations = request.MaxOperations ?? python.Value.MaxOperations;
        if (calls < 1 || calls > python.Value.MaxCalls || operations < calls || operations > python.Value.MaxOperations ||
            request.TrainingPhases && (calls < 2 || operations < 2) ||
            request.MaxTransferBytes is < 1 or > (2L << 30) ||
            request.MaxTransferBytes > ((long)options.MaxModelMiB + 2L * options.MaxInputMiB) << 20 ||
            request.DurationSeconds is < 1 or > 600 || request.DurationSeconds > quotes.Value.LifetimeMinutes * 60L ||
            request.ScopeSha256 is not { Length: 64 } ||
            !request.ScopeSha256.All(char.IsAsciiHexDigit))
            throw new AdmissionException(422, "Invalid region session limits or scope.");

        var now = clock.GetUtcNow();
        var standard = rates.Value.Compute(1, 1, 0, false, false);
        var large = rates.Value.Compute(1, RateCard.StandardMemoryPerItem + 1, 0, false, false);
        var ceiling = large.Maximum > standard.Maximum ? large : standard;
        // Freeze the maximum only across processors eligible for this session.
        if (TrainingBilling.MayQuoteRegion(Processor.Gpu, request.TrainingPhases))
        {
            var gpu = rates.Value.Compute(1, 1, 1, true, false);
            if (gpu.Maximum > ceiling.Maximum) ceiling = gpu;
        }
        if (TrainingBilling.MayQuoteRegion(Processor.Npu, request.TrainingPhases))
        {
            var npu = rates.Value.Compute(1, 1, 0, false, true);
            if (npu.Maximum > ceiling.Maximum) ceiling = npu;
        }
        ceiling = ceiling with { RegionVersion = RegionSourceDigests.Version, TrainingPhases = request.TrainingPhases };
        var unit = run.PriceForTarget(ceiling);
        var expires = now.AddSeconds(request.DurationSeconds);
        var row = new RegionSession
        {
            Id = Guid.NewGuid(), UserId = owner, Target = run.Target, ScopeSha256 = request.ScopeSha256,
            MaxCalls = calls, RemainingOperations = operations, RemainingBytes = request.MaxTransferBytes,
            ExpiresAtUtc = expires.UtcDateTime, UnitPrice = unit.Freeze()
        };
        // The quote is uncharged. Include closed quotes in the issuance limit until expiry.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (await db.Users.Where(u => u.Id == owner && u.IsActive)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.ConcurrencyStamp, u => u.ConcurrencyStamp), token) != 1)
                throw new AdmissionException(401, "Inactive account.");
            if (await Outstanding(db, owner, now.UtcDateTime, token) >= quotes.Value.RegionQuotesPerOwner)
                throw new AdmissionException(429, "Too many recent region quotes.");
            db.RegionSessions.Add(row);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
            await tx.CommitAsync(token);
            db.ChangeTracker.AcceptAllChanges();
        }, ct);
        return new RegionQuoteDto(row.Id.ToString("N"), expires, run.Target, FrozenPrice.Usd(unit.Maximum),
            FrozenPrice.Usd(unit.Maximum * calls), request.ScopeSha256, calls, operations)
        {
            RegionReuseVersion = RegionSourceDigests.Version,
            ReuseSources = true,
            TrainingPhases = request.TrainingPhases
        };
    }

    internal async Task<RegionGrant?> GrantAsync(string owner, RunContext run, string id, int sequence, long output,
        RegionWorkload workload, CancellationToken ct)
    {
        if (run.KeyId != null || !Guid.TryParseExact(id, "N", out var key) ||
            sequence < 1 || output <= 0 || output > (long)limits.Value.MaxInputMiB << 20) return null;
        var session = await Find(db, owner, run.Target, key, ct);
        if (session == null || session.ClosedAtUtc != null || session.ExpiresAtUtc <= clock.GetUtcNow().UtcDateTime ||
            sequence > session.MaxCalls || sequence > session.Sequence + 1) return null;
        var unit = FrozenPrice.Restore(session.UnitPrice);
        return unit.RegionVersion == RegionSourceDigests.Version && unit.Unit == "item" && unit.RegionPhase == null &&
            TrainingBilling.MayQuoteRegion(TrainingBilling.PricedDevice(unit), unit.TrainingPhases)
            ? new RegionGrant(session, unit, sequence, output, workload) : null;
    }
}
