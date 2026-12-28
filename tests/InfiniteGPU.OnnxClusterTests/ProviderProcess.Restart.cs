using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Endpoints;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.DispatchTests;
using InfiniteGPU.TrainingTests.Integration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using User = InfiniteGPU.Backend.Data.Entities.ApplicationUser;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class ProviderProcess
{
    internal enum RestartStep { Enable, OtherAccount, Restore, Pause, Paused }
    internal sealed record RestartProbe(Guid Profile, RestartStep Step);

    private static readonly SharingPreferences Saved = new(RamGiB: 2, CacheGiB: 4, Threads: 1,
        Accelerators: false, Direct: true, MinimumGrossHourly: .125m, Enabled: true);

    // The test child can refer only to this run's throwaway directory, never to the user's profile.
    private static DirectoryInfo RestartDirectory(Guid id)
    {
        var path = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"InfiniteGPU-Restart-{id:N}"));
        if (id == Guid.Empty || !path.Exists || (path.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Expected an isolated sharing profile.");
        return path;
    }

    private static async Task CheckBootAsync(BackgroundWorkService worker, RestartStep step)
    {
        if (!worker.SharingAccountReady || !worker.SharingStatus.SignedIn)
            throw new InvalidOperationException("The worker did not verify its identity.");
        var initial = step switch
        {
            RestartStep.Enable or RestartStep.OtherAccount => new SharingPreferences { FirstSetup = true }.Fit(worker.SharingCapacityNow()),
            RestartStep.Restore or RestartStep.Pause => Saved,
            RestartStep.Paused => Saved with { Enabled = false },
            _ => throw new InvalidDataException("Unexpected restart step.")
        };
        if (worker.Preferences != initial || worker.SharingStatus.Enabled != initial.Enabled ||
            worker.SharingStatus.Direct != (initial.Enabled && initial.Direct))
            throw new InvalidOperationException("The worker did not restore the expected consent.");
        if (step is RestartStep.Enable or RestartStep.Pause)
            await worker.ApplySharingAsync(worker.SharingStatus.Generation, Saved with { Enabled = step == RestartStep.Enable });
    }

    internal static async Task<int> VerifySharingRestartAsync(CancellationToken ct)
    {
        var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("TestHost/appsettings.json").Build();
        await using var catalog = new TestDatabase(settings, ct);
        await catalog.CreateAsync();
        await using var db = catalog.Open();
        const string first = "sharing-fixture", second = "sharing-other";
        foreach (var user in new[] { first, second }) db.Users.Add(new User { Id = user, UserName = user, IsActive = true });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var identity = new LoopbackIdentity();
        await using var server = await LoopbackHost.StartAsync(catalog.DbOptions, settings, ct, services =>
        {
            identity.Configure(services);
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddIdentityCore<User>().AddEntityFrameworkStores<AppDbContext>();
            services.Configure<FrontendOptions>(settings.GetSection("Frontend"));
            services.AddAuthHandlers();
            services.AddScoped<ApiKeyAuthenticationService>();
        }, app => app.MapAuthEndpoints());

        var profile = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), $"InfiniteGPU-Restart-{profile:N}");
        if (Directory.Exists(root)) throw new IOException("Sharing profile already exists.");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var step in Enum.GetValues<RestartStep>())
            {
                bool other = step == RestartStep.OtherAccount;
                bool personal = step is not (RestartStep.Enable or RestartStep.Restore);
                string owner = other ? second : first;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                var token = deadline.Token;
                await using var worker = await StartAsync(server.BaseAddress, 0, "restart", identity.Issue(owner),
                    personal, constrained: false, profile: false, token, restart: new(profile, step));
                while (await Connected(db, personal, token) != 1) await Task.Delay(100, token);
                var device = await db.Devices.AsNoTracking().SingleAsync(d => d.IsConnected, token);
                var offer = JsonSerializer.Deserialize<HardwareCapabilitiesDto>(device.HardwareCapabilitiesJson!, JsonSerializerOptions.Web);
                if (device.ProviderUserId != owner || device.DeviceIdentifier != worker.Device ||
                    offer is not { Engines.Limits: { } limits } || offer.PersonalOnly != personal ||
                    offer.MinimumGrossHourly != (other ? 0m : Saved.MinimumGrossHourly) ||
                    (!other && (limits.RamBytes != (long)Saved.RamGiB << 30 || limits.DiskBytes != (long)Saved.CacheGiB << 30 ||
                        offer.CpuCoreCount != Saved.Threads || offer.Engines.AcceleratorsAllowed != Saved.Accelerators)))
                    throw new InvalidOperationException($"Unexpected persisted offer at {step}.");

                var result = await worker.FinishAsync(token);
                if (result.Id != worker.Id || result is not { Executions: 0, Starts: 0, Received: 0, Sent: 0 })
                    throw new InvalidOperationException("Unexpected workload in a sharing-only check.");
                while (await db.Devices.AnyAsync(d => d.IsConnected, token)) await Task.Delay(100, token);
                Console.WriteLine($"PASS sharing restart {step}, authenticated {(personal ? "personal" : "public")} offer and clean disconnect.");
            }
            return 0;
        }
        finally { RestartDirectory(profile).Delete(recursive: true); }
    }
}
