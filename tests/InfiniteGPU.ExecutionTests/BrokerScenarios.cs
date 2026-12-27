using System.Net;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios(TestDatabase database)
{
    private sealed record Group(ClusterJob Job, WorkerLease[] Leases, string Owner = "", RunTarget Target = RunTarget.Network);
    private sealed record State(TaskState Status, int Completed, int Pending, int Open, int Earnings, int Charges);
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<State?>> Status =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.Tasks.AsNoTracking().Where(t => t.Id == id).Select(t => new State(t.Status,
                t.Subtasks.Count(s => s.Status == SubtaskStatus.Completed),
                t.Subtasks.Count(s => s.Status == SubtaskStatus.Pending),
                db.ExecutionLeases.Count(l => l.Subtask.TaskId == t.Id && l.ReleasedAtUtc == null),
                db.Earnings.Count(e => e.TaskId == t.Id), db.Withdrawals.Count(w => w.TaskId == t.Id)))
                .SingleOrDefault());

    private readonly CancellationToken _ct = database.Token;
    private static LanguageOptions Limits(int connect = 15, int maxSessions = 8, int relay = 4) => new()
    {
        MaxSessions = maxSessions, MaxWorkers = 24, FrameMiB = 1, MaxRelayMiB = relay, MaxHourlyRelayMiB = 16,
        StartupSeconds = 30, IdleSeconds = 10, WorkSeconds = 30, ConnectSeconds = connect,
        MaxNewTokens = 16, MaxTrainingSteps = 64
    };

    internal async Task RunAsync()
    {
        await ReplacementAsync();
        await ReservationsAsync();
        await ReaderReservationsAsync();
        await TensorBrokerAsync();
        await TransportAsync();
        await FailuresAsync();
        await QuotaAsync();
        await CheckPaymentsAsync();
    }

    private async Task<WebApplication> HostAsync(LanguageOptions limits, bool completions = false,
        DbCommandInterceptor? trace = null, int layers = 2)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing", Args = [], ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<TimeProvider>(database.Clock);
        var dbOptions = trace == null ? database.DbOptions :
            new DbContextOptionsBuilder<AppDbContext>(database.DbOptions).AddInterceptors(trace).Options;
        builder.Services.AddScoped(_ => new AppDbContext(dbOptions));
        builder.Services.AddScoped(sp => database.Service(sp.GetRequiredService<AppDbContext>()));
        builder.Services.AddSingleton(Options.Create(limits));
        builder.Services.AddScoped<LanguageStore>();
        builder.Services.AddSingleton<RelayQuota>();
        builder.Services.AddSingleton<RecentRoutes>();
        builder.Services.AddSingleton<ExecutionBroker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ExecutionBroker>());
        if (completions) ConfigureCompletions(builder, layers);
        var app = builder.Build();
        try
        {
            app.UseWebSockets();
            if (completions)
            {
                app.UseRouting();
                app.UseRateLimiter();
                app.UseAuthentication();
                app.UseAuthorization();
                app.MapOpenAiCompatibility();
            }
            app.MapGet(ClusterProtocol.Session, (HttpContext http, ExecutionBroker broker) => broker.AcceptAsync(http, null));
            app.MapGet(ClusterProtocol.Link + "{slot:int}",
                (HttpContext http, ExecutionBroker broker, int slot) => broker.AcceptAsync(http, slot));
            await app.StartAsync(_ct);
            Require(new Uri(app.Urls.Single()).IsLoopback);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private async Task<Group> SeedAsync(int count, bool tied = false, int tokens = 1, int expiry = 120, int context = 64,
        bool tensor = false, bool training = false, RunTarget target = RunTarget.Network, bool zip64 = false)
    {
        await using var db = database.Open();
        var now = database.Clock.GetUtcNow().UtcDateTime;
        var id = Guid.NewGuid();
        var owner = $"owner-{id:N}";
        db.Users.Add(new Entity.ApplicationUser { Id = owner, UserName = owner, Balance = 20m });
        // Admission locks the persisted account and checks its available balance before insert.
        await db.SaveChangesAsync(_ct);
        var config = new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = tensor ? 1 : count, HiddenSize = 64, IntermediateSize = 96,
            NumAttentionHeads = tensor ? 2 : 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = Math.Max(512, context), VocabSize = 1024,
            TieWordEmbeddings = tied
        };
        var model = new HubRevision("synthetic/model", new string('b', 40), false, config);
        if (zip64)
            model = model with { Sources = [new PipelineFile("pytorch_model.bin", "pytorch_model.bin", 4L << 30, null)] };
        var work = new Workload(context, 16, ReturnToEmbedding: tied, AdapterRank: training ? 4 : 0)
            { TrainingOnly = training };
        var ranges = Enumerable.Range(0, count).Select(i => new LayerRange(i, 1)).ToArray();
        if (tensor)
        {
            var pending = PipelinePlanner.WaitingStages(config.Shape, work, [], count, 24);
            for (int i = 0; i < count; i++)
                ranges[i] = training ? pending[i].Layers : pending[i].Layers with { Slice = pending[i].Layers.Slice! with
                {
                    FirstToken = i * config.VocabSize / count,
                    TokenCount = (i + 1) * config.VocabSize / count - i * config.VocabSize / count
                } };
        }
        var job = new ClusterJob(id, model, work, ranges, training ? 0 : tokens, training ? 1 : 0,
            training ? .01 : 0, 64, 1048576);
        var specs = ranges.Select((r, i) => new LanguageStageDto(model.Repository, model.Commit, i,
            count, r.Start, 1, config.NumHiddenLayers, 1L << 28, 1L << 20, work.AdapterRank)).ToArray();
        var plan = new LanguagePlanDto(model.Repository, model.Commit, false, count, 64, 0, specs);
        var scope = new RunContext { Target = target };
        var task = await new LanguageStore(db, database.Clock, scope: scope).InsertAsync(owner,
            new LanguageTaskRequest { TaskId = id, Model = model.Repository, Prompt = "private synthetic text",
                Type = training ? TaskType.Train : TaskType.Inference, AdapterRank = work.AdapterRank },
            new PreparedJob(plan, job, new Guid?[count]), _ct);
        task.Status = TaskState.InProgress;
        var leases = new WorkerLease[count];
        for (int i = 0; i < count; i++)
        {
            bool own = target == RunTarget.Personal || target == RunTarget.Mixed && i % 2 == 0;
            var name = own ? owner : $"worker-{id:N}-{i % 2}";
            if (i < 2 && !own) db.Users.Add(new Entity.ApplicationUser { Id = name, UserName = name });
            var device = new Entity.Device
            {
                ProviderUserId = name, DeviceIdentifier = $"native-{id:N}-{i}", LastConnectionId = $"connection-{i}",
                TotalRamBytes = 16L << 30, AvailableRamBytes = 14L << 30, AvailableDiskBytes = 8L << 30,
                LanguageMemoryBytes = 2L << 30, LanguageCacheBytes = 4L << 30, MaxConcurrentTasks = 1,
                SupportsLanguage = true, ProtocolVersion = zip64 ? DecoderPlacement.Zip64Protocol :
                    training ? HardwareCapabilitiesDto.TensorTrainingProtocol :
                    tensor ? HardwareCapabilitiesDto.TensorProtocol :
                    HardwareCapabilitiesDto.NativeDecoderProtocol,
                IsConnected = true, CapabilitiesMeasuredAtUtc = now
            };
            var sub = task.Subtasks.Single(s => s.ShardIndex == i);
            sub.Status = SubtaskStatus.Executing;
            sub.Device = device;
            sub.AssignedProviderId = name;
            sub.AssignedAt = now.AddSeconds(-10);
            sub.StartedAt = now.AddSeconds(-9);
            var lease = new Entity.ExecutionLease
            {
                Device = device, Subtask = sub, ProviderUserId = name,
                AcquiredAtUtc = sub.AssignedAt.Value, ExpiresAtUtc = now.AddSeconds(expiry)
            };
            db.ExecutionLeases.Add(lease);
            leases[i] = new WorkerLease(sub.Id, lease.Id, device.Id, name, device.LastConnectionId);
        }
        await db.SaveChangesAsync(_ct);
        return new Group(job, leases, owner, target);
    }

    private async Task<LanguageTicketDto> JoinAsync(ExecutionBroker broker, WorkerLease lease)
    {
        await using var db = database.Open();
        return await broker.JoinAsync(new LanguageStore(db, database.Clock), lease.ProviderId,
            new LanguageTicketRequest(lease.SubtaskId, lease.LeaseId), _ct);
    }

    private async Task<State> StateAsync(Group group)
    {
        await using var db = database.Open();
        return Present(await Status(db, group.Job.TaskId, _ct));
    }

    private async Task ReservationsAsync()
    {
        foreach (var count in new[] { 1, 3, 24 })
        {
            var limits = Limits();
            var group = await SeedAsync(count);
            await using var app = await HostAsync(limits);
            var broker = app.Services.GetRequiredService<ExecutionBroker>();
            var lease = group.Leases[0];
            await ThrowsAsync<UnauthorizedAccessException>(() => JoinAsync(broker, lease with { ProviderId = lease.ProviderId.ToUpperInvariant() }));
            await ThrowsAsync<UnauthorizedAccessException>(() => JoinAsync(broker, lease with { SubtaskId = Guid.NewGuid() }));

            if (count == 3)
            {
                // A stale connected row may predate the registration-time capability check.
                await using var earlier = database.Open();
                var stale = earlier.Devices.Where(d => d.Id == lease.DeviceId && d.SupportsLanguage);
                Require(await stale.ExecuteUpdateAsync(b => b.SetProperty(d => d.ProtocolVersion, 2), _ct) == 1);
                await ThrowsAsync<UnauthorizedAccessException>(() => JoinAsync(broker, lease));
                Require(await stale.ExecuteUpdateAsync(b =>
                    b.SetProperty(d => d.ProtocolVersion, HardwareCapabilitiesDto.NativeDecoderProtocol), _ct) == 1);
            }

            var sql = database.Sql;
            sql.Reset();
            var tickets = await Task.WhenAll(group.Leases.Select(l => JoinAsync(broker, l)));
            Require(tickets.DistinctBy(t => t.Ticket).Count() == count && tickets.All(t => t.Ticket.Length == 64));
            var selects = sql.Statements;
            Require(selects.Length == count + 1);
            Require(selects.Count(q => q.Contains("[ExecutionSpecJson]")) == 1);
            Require(selects.Count(q => q.Contains("[Params]")) == 1);
            Require((await JoinAsync(broker, lease)).Ticket == tickets[0].Ticket);

            await using var db = database.Open();
            var store = new LanguageStore(db, database.Clock);
            var permission = await store.AuthorizeAsync(new(lease.SubtaskId, lease.LeaseId), lease.ProviderId, _ct);
            sql.Reset();
            sql.CaptureNextSelect = count == 24;
            var (members, expires) = await store.ActiveAsync(permission, limits, _ct);
            Require(members.Length == count && members[0].Assignment.Prompt == "private synthetic text" &&
                members.Skip(1).All(m => m.Assignment.Prompt is null));
            Require(sql.Statements.Length == 1 && sql.Statements[0].Contains("TOP("));
            if (count == 24) await sql.InspectPlanAsync("broker cohort", db, _ct);
            sql.Reset();
            sql.CaptureNextSelect = count == 24;
            Require(await store.ExpiryAsync(members, _ct) == expires && sql.Statements.Length == 1);
            Require(!sql.Statements[0].Contains("[ExecutionSpecJson]") && !sql.Statements[0].Contains("[Params]"));
            if (count == 24) await sql.InspectPlanAsync("broker leases", db, _ct);
            await broker.StopAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Require(await StateAsync(group) is { Open: 0, Completed: 0, Earnings: 0, Charges: 0 } state && state.Pending == count);
            await app.StopAsync(_ct);
            Console.WriteLine($"PASS {count} broker seats, {selects.Length} SQL (one full cohort), 1 SQL per lease check, private prompt, shutdown.");
        }
    }
}
