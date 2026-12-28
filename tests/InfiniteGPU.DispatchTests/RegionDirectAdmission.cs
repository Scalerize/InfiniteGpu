using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Application;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<DateTime>> DirectLeaseStart =
        EF.CompileAsyncQuery((AppDbContext context, Guid lease, CancellationToken ct) =>
            context.ExecutionLeases.Where(l => l.Id == lease).Select(l => l.AcquiredAtUtc).Single());

    private async Task DirectGrantChangesAsync(AppDbContext db, RegionRendezvous broker,
        WorkerConnection phone, Guid task, Guid lease)
    {
        var acquired = await DirectLeaseStart(db, lease, _ct);
        var hardware = Present(phone.Capabilities) with { DirectRegions = false };
        var snapshot = JsonSerializer.Serialize(hardware, JsonSerializerOptions.Web);
        // Model the interval between a committed change and the in-memory registration update.
        // Keep the live connection intact, and roll back every injected change before the real claim.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var mutation = await db.Database.BeginTransactionAsync(_ct);
            var device = db.Devices.Where(d => d.Id == phone.Id);
            Require(await device.ExecuteUpdateAsync(s => s.SetProperty(d => d.PersonalOnly, true), _ct) == 1);
            Require(await broker.ClaimAsync(db, phone, task, lease, _ct) == null);
            Require(await device.ExecuteUpdateAsync(s => s.SetProperty(d => d.PersonalOnly, false)
                .SetProperty(d => d.LastConnectedAtUtc, acquired.AddTicks(1)), _ct) == 1);
            Require(await broker.ClaimAsync(db, phone, task, lease, _ct) == null);
            Require(await device.ExecuteUpdateAsync(s => s.SetProperty(d => d.LastConnectedAtUtc, acquired)
                .SetProperty(d => d.HardwareCapabilitiesJson, snapshot), _ct) == 1);
            Require(await broker.ClaimAsync(db, phone, task, lease, _ct) == null);
            await mutation.RollbackAsync(_ct);
        });
        Console.WriteLine("PASS SQL direct claim rejects public-to-private switch, +1 datetime2 tick and withdrawn device consent before live refresh.");
    }

    private async Task PrivateDirectRegionsAsync(AppDbContext db, TaskAssignmentService service,
        HttpClient http, string token)
    {
        foreach (var (path, target) in new[] { ("/api/personal/tasks/", RunTarget.Personal),
                     ("/api/mixed/tasks/", RunTarget.Mixed) })
        {
            var hardware = PortablePhone();
            string name = $"own-direct-{target}";
            Require(await database.Registry(db).JoinAsync(Requester, name, $"{name}-denied",
                hardware with { PersonalOnly = true }, _ct) == null);
            var phone = await ConnectAsync(db, name, Requester, hardware);
            LiveWorkers.Register(phone);
            try
            {
                var limits = new RegionQuoteRequest(1, 128, 300, new string('a', 64));
                using var offer = await HostRequestAsync(http, path + "region-quote", token, limits);
                Require(offer.IsSuccessStatusCode);
                var quote = Present(await offer.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                Require(quote.Target == target);
                var hint = RegionHint() with { Steps = 2, PortableProfile = WorkerEngineProfileDto.PortableRegionProfile };
                var request = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), hint);
                var policy = new DirectPolicy();
                policy.CurrentValue.PhoneSharingEnabled = true;
                var direct = new RegionRendezvous(database.Clock, policy);
                var reconnect = new RegionRendezvous(database.Clock, policy);
                var task = request.Task.TaskId;
                using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                foreach (var broker in new[] { direct, reconnect })
                    Require(await broker.OpenAsync(db, Requester, "owner", Guid.Parse(quote.QuoteId), task,
                        Description("12"), disconnect.Token));
                using var created = await HostRequestAsync(http, path + "region", token, request);
                Require(created.StatusCode == HttpStatusCode.Created);
                var work = request.Task.InitialSubtaskId!.Value;
                var lease = Lease(Present(await service.AcceptSubtaskAsync(work, Requester, phone.Id, _ct)));
                Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
                Require(await direct.ClaimAsync(db, phone, task, lease.LeaseId, _ct) == Description("12"));
                Require(await direct.AnswerAsync(db, phone, task, lease.LeaseId, Description("34"), _ct));
                Require(await direct.WaitAsync(db, Requester, "owner", task, _ct) == Description("34"));

                // A new profile on the same connection must not inherit the direct window.
                Advance(1);
                var previous = phone;
                phone = Present(await database.Registry(db).JoinAsync(Requester, name, phone.ConnectionId, hardware, _ct));
                LiveWorkers.Register(phone);
                Require(phone.Id == previous.Id && phone.RegisteredAtUtc > previous.RegisteredAtUtc);
                Require(await reconnect.ClaimAsync(db, phone, task, lease.LeaseId, _ct) == null);
                await disconnect.CancelAsync();
                var file = ArtifactReference.Create(task, work, TaskUploadFileType.Output, "y", "npy");
                var outputs = new[] { TensorFileResult.Create("y", file, new string('b', 64), "Binary", "npy") };
                Require(Present(await service.CompleteSubtaskAsync(lease, Result(lease, 1, "cpu", .01, outputs), _ct)).TaskCompleted);
                await CheckPortableReceiptAsync(db, http, token, task, work, "cpu", owned: true);
                Require((await FinancialStateAsync(db)).Reserved == 0);
                Console.WriteLine($"PASS direct {target} owner with sharing enabled, same-connection rejoin refused for old direct lease, storage completion free.");
            }
            finally { LiveWorkers.Remove(phone); }
        }
    }
}
