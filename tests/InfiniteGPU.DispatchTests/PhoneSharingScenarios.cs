using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task PhoneSharingAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct);
        const string key = "Dispatch:PhoneSharingEnabled";
        await using var app = await StartHostAsync(new FakeGateway(), true, configure: cfg => cfg[key] = "false");
        using var http = HostClient(app);
        await using var scope = app.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<WorkerRegistry>();
        var phone = ProfiledHardware();
        var token = Jwt(app, Provider);
        async Task AssertSessionAsync(bool enabled)
        {
            using var response = await HostRequestAsync(http, "/api/auth/session", token);
            Require(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
            Require(body.GetProperty("account").GetString() == Provider &&
                body.GetProperty("phoneSharingEnabled").GetBoolean() == enabled);
        }
        void Change(bool enabled)
        {
            app.Configuration[key] = enabled.ToString();
            ((IConfigurationRoot)app.Configuration).Reload();
        }
        WorkerConnection? mobile = null, desktop = null;
        try
        {
            await AssertSessionAsync(false);
            Require(await registry.JoinAsync(Provider, "phone", "off", phone, _ct) == null);
            Require(await registry.JoinAsync(Provider, "phone", "mine", phone with { PersonalOnly = true }, _ct) == null);
            desktop = Present(await registry.JoinAsync(Provider, "desktop", "pc", Hardware(), _ct));
            LiveWorkers.Register(desktop);
            Change(true);
            await AssertSessionAsync(true);
            Require(await registry.JoinAsync(Provider, "phone", "private", phone with { PersonalOnly = true }, _ct) == null);
            mobile = Present(await registry.JoinAsync(Provider, "phone", "on", phone, _ct));
            LiveWorkers.Register(mobile);
            Require(await ProfileFor(db, Provider, "phone", _ct) != null);
            Require(await registry.DisconnectDisabledPhonesAsync(_ct) == 0);
            Change(false);
            await AssertSessionAsync(false);
            Require(!LiveWorkers.ExcludePhones([mobile.Id, desktop.Id]).Contains(mobile.Id));
            await registry.DisconnectDisabledPhonesAsync(_ct);
            Require(!LiveWorkers.IsCurrent(mobile) && LiveWorkers.IsCurrent(desktop));
            Require(await ProfileFor(db, Provider, "phone", _ct) == null &&
                await ProfileFor(db, Provider, "desktop", _ct) != null);
            Require(await registry.JoinAsync(Provider, "phone", "denied", phone, _ct) == null);
            Change(true);
            mobile = Present(await registry.JoinAsync(Provider, "phone", "back", phone, _ct));
            Require(await ProfileFor(db, Provider, "phone", _ct) != null);
            Console.WriteLine("OK phone sharing. Authenticated session, live off/on/off/on, public only when enabled, private refused, desktop retained.");
        }
        finally
        {
            foreach (var worker in new[] { mobile, desktop })
                if (worker != null)
                {
                    LiveWorkers.Remove(worker);
                    await registry.DisconnectAsync(worker, _ct);
                }
            await app.StopAsync(CancellationToken.None);
        }
    }
}
