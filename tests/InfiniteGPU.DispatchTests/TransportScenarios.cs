using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static HubConnection CreateClient(Uri host, string user, string device)
    {
        return new HubConnectionBuilder()
            .WithUrl(new Uri(host, $"/taskhub?deviceIdentifier={Uri.EscapeDataString(device)}"),
                options => options.Headers[LoopbackHost.UserHeader] = user)
            .Build();
    }

    private async Task TransportAsync()
    {
        await using var db = database.Open();
        await using var app = await LoopbackHost.StartAsync(database.DbOptions, database.Settings, _ct,
            services => services.AddSingleton<TimeProvider>(database.Clock));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = app.BaseAddress };
        using (var anonymous = await http.GetAsync("/api/subtasks/available", _ct))
            Require(anonymous.StatusCode == HttpStatusCode.Unauthorized);
        foreach (var route in new[] { "devices", "history" })
        {
            using var anonymous = await http.GetAsync("/api/subtasks/" + route, _ct);
            Require(anonymous.StatusCode == HttpStatusCode.Unauthorized);
        }
        http.DefaultRequestHeaders.Add(LoopbackHost.UserHeader, Provider);
        foreach (var route in new[] { "devices?identifier=" + new string('x', 129),
            "history?deviceId=" + Guid.Empty, "history?cursorId=" + Guid.NewGuid(), "history?take=0" })
        {
            using var invalid = await http.GetAsync("/api/subtasks/" + route, _ct);
            Require(invalid.StatusCode == HttpStatusCode.BadRequest);
        }
        using (var invalid = await http.GetAsync("/api/subtasks/available?take=0", _ct))
            Require(invalid.StatusCode == HttpStatusCode.BadRequest);
        using (var invalid = await http.GetAsync("/api/subtasks/device?identifier=left&cursorId=" + Guid.NewGuid(), _ct))
            Require(invalid.StatusCode == HttpStatusCode.BadRequest);

        await using var owner = CreateClient(app.BaseAddress, Requester, "requester");
        await using var browser = CreateClient(app.BaseAddress, Provider, "browser");
        await using var left = CreateClient(app.BaseAddress, Provider, "left");
        await using var right = CreateClient(app.BaseAddress, Provider, "right");
        var offers = Channel.CreateUnbounded<(HubConnection Client, ExecutionRequestedDto Work)>();
        var status = Channel.CreateUnbounded<AvailableSubtasksChangedDto>();
        var completed = Channel.CreateUnbounded<TaskDto>();
        var progress = Channel.CreateUnbounded<SubtaskProgressUpdateDto>();
        foreach (var client in new[] { owner, browser, left, right })
            client.On<ExecutionRequestedDto>("OnExecutionRequested", work => { offers.Writer.TryWrite((client, work)); });
        browser.On<AvailableSubtasksChangedDto>("OnAvailableSubtasksChanged", update => { status.Writer.TryWrite(update); });
        owner.On<TaskDto>("TaskCompleted", task => { completed.Writer.TryWrite(task); });
        owner.On<SubtaskProgressUpdateDto>("OnProgressUpdate", update => { progress.Writer.TryWrite(update); });
        await Task.WhenAll(owner.StartAsync(_ct), browser.StartAsync(_ct), left.StartAsync(_ct), right.StartAsync(_ct));
        await ThrowsAsync<HubException>(() => left.InvokeAsync("PausePublicSharing", _ct));
        await ThrowsAsync<HubException>(() => left.InvokeAsync("JoinProfiledTasks", Hardware(protocol: 1), _ct));
        await browser.InvokeAsync("ObserveAvailableTasks", _ct);
        await left.InvokeAsync("JoinProfiledTasks", Hardware(), _ct);
        await right.InvokeAsync("JoinProfiledTasks", Hardware(), _ct);
        await owner.InvokeAsync("JoinProfiledTasks", Hardware() with { PersonalOnly = true }, _ct);
        Require(TaskHub.GetConnectedNodesCount() == 2 && TaskHub.GetConnectedProvidersCount() == 1);
        Require(TaskHub.GetConnectionStats() == (2, 1, 2));

        var job = await OneAsync(db);
        await owner.InvokeAsync("JoinTask", job.TaskId, _ct);
        await ThrowsAsync<HubException>(() => browser.InvokeAsync("JoinTask", job.TaskId, _ct));
        await ThrowsAsync<HubException>(() => browser.InvokeAsync("AcceptSubtask", job.Id, _ct));
        await left.InvokeAsync("BroadcastAvailableTasks", _ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var (worker, work) = await offers.Reader.ReadAsync(timeout.Token);
        var redacted = await status.Reader.ReadAsync(timeout.Token);
        Require(worker == left || worker == right);
        Require(work.Subtask.Id == job.Id && work.LeaseId != Guid.Empty && work.Subtask.ParametersJson == job.Params);
        Require(redacted.SubtaskId == job.Id && redacted.Subtask.ParametersJson == "{}" &&
            redacted.Subtask.ExecutionSpec == null && redacted.CreatedByUserId == null);
        var bystander = worker == left ? right : left;
        var before = await TestQueries.State(db, job.Id, _ct);
        Require(before is { Status: SubtaskStatus.Assigned, LiveLeases: 1 });
        await ThrowsAsync<HubException>(() => bystander.InvokeAsync("ReportLeaseProgress", job.Id, work.LeaseId, 20, _ct));
        await ThrowsAsync<HubException>(() => worker.InvokeAsync("ReportLeaseProgress", job.Id, Guid.Empty, 20, _ct));
        await ThrowsAsync<HubException>(() => worker.InvokeAsync("ReportProgress", job.Id, 80, _ct));
        await ThrowsAsync<HubException>(() => worker.InvokeAsync("AcknowledgeExecutionStart", job.Id, _ct));
        Require(await TestQueries.State(db, job.Id, _ct) == before);
        await worker.InvokeAsync("ReportLeaseProgress", job.Id, work.LeaseId, 35, _ct);
        var tick = await progress.Reader.ReadAsync(timeout.Token);
        Require(tick.Progress == 35 && tick.Subtask.Id == job.Id);
        Console.WriteLine("OK SignalR rejects ReportProgress, AcknowledgeExecutionStart and empty or foreign leases without any state change.");

        var lease = new WorkerLease(job.Id, work.LeaseId, work.Subtask.DeviceId!.Value, Provider, worker.ConnectionId);
        using (var rejected = await http.PostAsJsonAsync($"/api/subtasks/{job.Id}/environment", new
        {
            DeviceId = lease.DeviceId, LeaseId = Guid.NewGuid(), OnnxModelReady = true
        }, _ct)) Require(rejected.StatusCode == HttpStatusCode.Conflict);

        using (var accepted = await http.PostAsJsonAsync($"/api/subtasks/{job.Id}/environment", new
        {
            lease.DeviceId, lease.LeaseId, OnnxModelReady = true
        }, _ct)) Require(accepted.StatusCode == HttpStatusCode.OK);

        Advance(10);
        // The size of one real 128-output grant exceeds the global SignalR default (32 KiB).
        var dto = Result(lease, outputs: new[] { new { tensorName = "token", payloadType = "Text", payload = new string('x', 44 * 1024) } });
        await ThrowsAsync<HubException>(() => bystander.InvokeAsync("SubmitResult", dto, _ct));
        await worker.InvokeAsync("SubmitResult", dto, _ct);
        var notification = await completed.Reader.ReadAsync(timeout.Token);
        Require(notification.Id == job.TaskId && notification.Status == TaskState.Completed);
        using (var replay = await http.PostAsJsonAsync($"/api/subtasks/{job.Id}/complete", new
        {
            lease.DeviceId, ResultsJson = JsonSerializer.Serialize(dto, JsonSerializerOptions.Web)
        }, _ct)) Require(replay.StatusCode == HttpStatusCode.OK);
        Require(!offers.Reader.TryRead(out _));
        Require((await TestQueries.State(db, job.Id, _ct)) is { Earnings: 1, Debits: 1 });
        var devices = Present(await http.GetFromJsonAsync<ProviderDevicesPage>("/api/subtasks/devices?identifier=left", _ct));
        Require(devices.Items.Count(d => d.IsCurrent) == 1);
        Require(devices.Items.Single(d => d.Id == lease.DeviceId) is { Connected: true, CompletedLast24Hours: 1 });
        var history = Present(await http.GetFromJsonAsync<ProviderHistoryItem[]>(
            $"/api/subtasks/history?deviceId={lease.DeviceId}&personal=false",
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } }, _ct));
        Require(history.Single().Id == job.Id && history.Single().Status == SubtaskStatus.Completed);
        await VerifyPersonalLeaseAsync(db, owner, left, offers.Reader, completed.Reader, status.Reader);
        await VerifyCompletionEnvelopeAsync(app.BaseAddress, lease);
        Console.WriteLine("OK isolated HTTP and SignalR, authenticated owner, redacted browser and private delivery to exactly one of two same-account devices.");
    }

    private async Task VerifyCompletionEnvelopeAsync(Uri host, WorkerLease lease)
    {
        await using var probe = CreateClient(host, Provider, "envelope");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await probe.StartAsync(_ct);
        // A full-size bounded message reaches authorization but cannot impersonate the worker.
        var bounded = Result(lease, outputs: new string('x', TensorFileResult.OutputBudget));
        await ThrowsAsync<HubException>(() => probe.InvokeAsync("SubmitResult", bounded, _ct));
        await probe.InvokeAsync("ObserveAvailableTasks", _ct);
        // Larger than the maximum result and all allowed SignalR framing, rejected before dispatch.
        var oversized = Result(lease, outputs: new string('x', _limits.MaxResultBytes + 1024));
        await probe.SendAsync("SubmitResult", oversized, _ct);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        Console.WriteLine("OK SignalR accepts a 44 KiB completion, preserves lease checks at 252 KiB and disconnects oversized senders.");
    }
}
