using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static partial class PhoneProviderTests
{
    // The test hub deliberately repeats every delivery. The phone must confirm lease ownership
    // with the server on each connection before downloading anything, including after a restart.
    private static async Task CheckInterruptedLeaseAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        var fixture = new PhoneTestState
        {
            DownloadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueDownload = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(fixture);
        await using var app = builder.Build();
        app.MapHub<PhoneTestHub>("/taskhub");
        await app.StartAsync(ct);
        var api = new Uri(app.Urls.Single());
        var policy = new TestPolicy { ServiceAvailable = true };
        RegionWorker Worker() => new(api, "storage.unit.test", "owner", "phone", "test-token", policy.Sample,
            new TestKernelHost(), () => new HttpClient(new TestStore(fixture)) { BaseAddress = api });

        await using (var first = new PhoneProvider(policy, Worker(), ct))
        {
            await first.ChangeAsync(new(true, first.Status().Generation, Preferences), ct);
            await fixture.DownloadStarted.Task.WaitAsync(ct);
            policy.ResourcesNow = Resources with { Wifi = false };
            first.Suspend();
            Check(first.Status() is { Enabled: true, Connected: false, SuspensionReason: "network" });
            await first.StopSharingAsync().WaitAsync(ct);
            Check(!policy.Running && !policy.Ready && !first.Status().Enabled);
        }

        int downloads = fixture.Downloads;
        var interrupted = fixture.Request;
        fixture.ExpiredLease = interrupted.LeaseId;
        fixture.Connection = null;
        policy.ResourcesNow = Resources;
        fixture.ContinueDownload.SetResult();
        await Reject<HubException>(() => Worker().RunAsync(() => Preferences, () => { }, () => { }, ct));
        Check(downloads > 0 && downloads == fixture.Downloads && !fixture.Result.Task.IsCompleted && fixture.Uploads == 0);

        fixture.Connection = null;
        var old = interrupted.Subtask;
        fixture.Request = new ExecutionRequestedDto
        {
            Subtask = new()
            {
                Id = Guid.NewGuid(), TaskId = old.TaskId, TaskType = old.TaskType,
                AssignedProviderId = old.AssignedProviderId, ResourceRequirements = old.ResourceRequirements,
                ParametersJson = old.ParametersJson, ExecutionSpec = old.ExecutionSpec
            },
            LeaseId = Guid.NewGuid(), ProviderUserId = interrupted.ProviderUserId,
            GraphBytes = interrupted.GraphBytes, RequestedAtUtc = DateTime.UtcNow
        };
        await using var restarted = new PhoneProvider(policy, Worker(), ct);
        Check(!restarted.Status().Enabled && !policy.Running);
        await restarted.ChangeAsync(new(true, restarted.Status().Generation, Preferences), ct);
        var result = await fixture.Result.Task.WaitAsync(ct);
        await WaitUntilAsync(() => restarted.Status().CompletedLastHour == 1);
        await restarted.StopSharingAsync().WaitAsync(ct);
        Check(result.SubtaskId != old.Id && result.SubtaskId == fixture.Request.Subtask.Id &&
            result.LeaseId == fixture.Request.LeaseId && fixture.Expected.AsSpan().SequenceEqual(fixture.Uploaded) &&
            fixture.Uploads == 1 && fixture.Registrations == 3 && !policy.Running);
        await app.StopAsync(ct);
        Console.WriteLine("PASS interrupted download, stale lease refused before transfer, one fresh lease and one upload.");
    }
}
