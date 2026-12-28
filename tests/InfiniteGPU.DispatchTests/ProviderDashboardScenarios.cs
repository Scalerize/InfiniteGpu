using InfiniteGPU.Backend.Features.Subtasks.Handlers;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task ProviderDashboardAsync()
    {
        await using var db = database.Open();
        var dashboard = new ProviderDashboardHandler(db, database.Clock, database.Options);
        var registry = database.Registry(db);
        var metrics = new DeviceMeasurementsDto
        {
            MetricsVersion = 2, Timestamp = database.Clock.GetUtcNow(), CalibratedAt = database.Clock.GetUtcNow(),
            CpuCores = 16, CpuFrequencyGhz = 4.7, CpuGflops = 85, GpuName = "GPU", GpuGflops = 214,
            MemoryAvailableGb = 12, MemoryTotalGb = 16, StorageFreeGb = 41, StorageTotalGb = 128
        };
        var first = await ConnectAsync(db, "dashboard", hardware: Hardware(execution: "gpu") with { Measurements = metrics });
        var second = await ConnectAsync(db, "dashboard-old");
        var foreign = await ConnectAsync(db, "dashboard", Other);
        var sample = new AvailableCapacityDto(GiB, GiB, GiB, 50, 5, 12)
        {
            Measurements = metrics with { MemoryAvailableGb = 10, NetworkUplinkMbps = 5 }
        };
        Require(!await registry.UpdateCapacityAsync(first, sample with { Measurements = metrics with { CpuGflops = double.NaN } }, _ct));
        Require(await registry.UpdateCapacityAsync(first, sample, _ct));
        Require(await registry.DisconnectAsync(second, _ct));

        var past = Jobs(7);
        past.Status = TaskState.Completed;
        var rows = past.Subtasks.ToArray();
        var dates = new[] { Now, Now.AddDays(-1), Now.AddDays(-1).AddTicks(-1), Now.AddTicks(1), Now, Now, Now };
        for (var i = 0; i < rows.Length; i++)
        {
            var worker = i == 4 ? second : i == 5 ? foreign : first;
            rows[i].DeviceId = worker.Id;
            rows[i].AssignedProviderId = worker.ProviderId;
            rows[i].Status = i == 6 ? SubtaskStatus.Failed : SubtaskStatus.Completed;
            rows[i].CreatedAt = Now.AddDays(-2);
            rows[i].CompletedAt = dates[i];
        }
        var personal = Jobs(owner: Provider);
        personal.Status = TaskState.Completed;
        var own = personal.Subtasks.Single();
        own.Status = SubtaskStatus.Completed;
        own.DeviceId = second.Id;
        own.AssignedProviderId = Provider;
        own.CompletedAt = Now;
        db.Tasks.AddRange(past, personal);
        await SaveAsync(db);

        database.Sql.Reset();
        database.Sql.CaptureNextSelect = true;
        var devices = await dashboard.DevicesAsync(Provider, "dashboard", null, _ct);
        Require(database.Sql.Statements.Length == 1 && devices.Next == null);
        await database.Sql.InspectPlanAsync("Provider devices", db, _ct);
        var local = devices.Items.Single(d => d.IsCurrent);
        Require(local.Id == first.Id && local.CompletedLast24Hours == 2 && local.Measurements == sample.Measurements);
        Require(devices.Items.Single(d => d.Id == second.Id) is { Connected: false, CompletedLast24Hours: 2,
            Measurements: { MemoryTotalGb: 16, MemoryAvailableGb: null } });
        Require(devices.Items.All(d => d.Id != foreign.Id));
        Require((await dashboard.DevicesAsync(Inactive, null, null, _ct)).Items.Count == 0);
        Require((await dashboard.HistoryAsync(Other, first.Id, null, null, null, 50, _ct)).Count == 0);
        Require((await dashboard.HistoryAsync(Provider, second.Id, true, null, null, 50, _ct)).Single().Id == own.Id);
        Require((await dashboard.HistoryAsync(Provider, second.Id, false, null, null, 50, _ct)).Single().Id == rows[4].Id);
        foreach (var count in new[] { 1, _limits.PageSize })
        {
            database.Sql.Reset();
            database.Sql.CaptureNextSelect = true;
            var page = await dashboard.HistoryAsync(Provider, null, null, null, null, count, _ct);
            var sql = database.Sql.Statements.Single();
            Require(page.Count == count && sql.Contains("TOP(") && sql.Contains("ORDER BY") &&
                !sql.Contains("[Params]") && !sql.Contains("[ExecutionSpecJson]") && !sql.Contains("[ResultData]"));
            await database.Sql.InspectPlanAsync("Provider history " + count, db, _ct);
        }
        var start = await dashboard.HistoryAsync(Provider, first.Id, null, null, null, 2, _ct);
        var end = await dashboard.HistoryAsync(Provider, first.Id, null, start[^1].CreatedAtUtc, start[^1].Id, 10, _ct);
        Require(start.Count == 2 && end.Count == 3 && start.Concat(end).Select(i => i.Id).Distinct().Count() == 5);
        Require(await registry.DisconnectAsync(first, _ct));
        Require(await registry.DisconnectAsync(foreign, _ct));
        Console.WriteLine("OK dashboard 24h boundaries, refresh, owner-only devices, offline history, filters, stable cursor, 1 SQL per page.");
    }
}
