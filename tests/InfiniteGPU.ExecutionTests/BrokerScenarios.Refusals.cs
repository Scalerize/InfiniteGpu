using System.Net;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private async Task AdmissionRefusalsAsync(WebApplication app, HttpClient http)
    {
        await using var db = database.Open();
        var wake = app.Services.GetRequiredService<DispatchWakeup>();
        var feed = app.Services.GetRequiredService<CompletionFeed>();

        // The last HTTP reader disappears between admission and the first visible token.
        var body = Present(JsonSerializer.SerializeToElement(ApiBody(workers: 1))
            .Deserialize<CompletionBody>(CompletionBody.Json));
        var input = CompletionInput.Parse(body, ApiOwner, "inactive-abandon", false, false,
            app.Services.GetRequiredService<IOptions<LanguageOptions>>().Value);
        var subscriber = feed.Listen(input, ApiOwner);
        Require((await subscriber.Admission).Job == input.Id);
        var inactive = await AssignAsync(app, 1);
        Require(await db.Users.Where(u => u.Id == ApiOwner)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.IsActive, false), _ct) == 1);
        var dispatcher = database.Service(db);
        Require(!await dispatcher.CancelTaskAsync(input.Id, ApiOwner, _ct));
        Require(!await dispatcher.AbandonCompletionAsync(input.Id, "other-owner", input.Digest, _ct));
        Require(!await dispatcher.AbandonCompletionAsync(input.Id, ApiOwner, new string('A', 64), _ct));
        Require(await StateAsync(inactive) is { Status: TaskState.InProgress, Open: 1 });
        await subscriber.DisposeAsync();
        var abandoned = await StateAsync(inactive);
        Require(await db.Users.Where(u => u.Id == ApiOwner)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.IsActive, true), _ct) == 1);
        Console.WriteLine($"Abandoned after deactivation: {abandoned.Status}, {abandoned.Open} leases.");

        // Another job exhausts the available balance while the new cohort is running.
        // Its final result may not leave a waiting customer or a retriable orphan.
        using var response = await ApiAsync(http, TextRoute, ApiBody(true, 1), key: _other,
            replay: "refused-charge", headers: true);
        Require(response.IsSuccessStatusCode);
        var group = await AssignAsync(app, 1);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        while (await wake.WaitAsync(TimeSpan.FromMilliseconds(10), _ct)) { }
        await Task.Delay(250, _ct);
        Require(await db.Users.Where(u => u.Id == "other-owner")
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.Balance, 0m), _ct) == 1);
        await session.Controls[0].SendJsonAsync(MessageKind.Progress, new ClusterProgress("inference", 1, 1, 0), _ct);
        await session.Controls[0].SendJsonAsync(MessageKind.Completed, Results(group, [])[0], _ct);
        Require(await wake.WaitAsync(TimeSpan.FromSeconds(8), _ct));
        var declined = await StateAsync(group);
        Console.WriteLine($"Settlement refused: {declined.Status}, {declined.Pending} pending, {declined.Open} leases.");
        Require(abandoned is { Status: TaskState.Failed, Pending: 0, Open: 0, Earnings: 0, Charges: 0 });
        Require(declined is { Status: TaskState.Failed, Pending: 0, Open: 0, Earnings: 0, Charges: 0 });
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(_ct));
        var failure = await EventAsync(reader);
        Require(failure?.GetProperty("error").GetProperty("code").GetString() == "execution_failed");
        Require(await EventAsync(reader) == null);
        await ErrorAsync(http, Present(response.Headers.Location).OriginalString, HttpStatusCode.Conflict, key: _other);
        Require(await db.Users.Where(u => u.Id == "other-owner" && u.Balance == 0m)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.Balance, 20m), _ct) == 1);
        Console.WriteLine("PASS abandoned inactive requester and failed group settlement leave no outstanding work or debit.");
    }
}
