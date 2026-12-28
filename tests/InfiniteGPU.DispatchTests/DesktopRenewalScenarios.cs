using InfiniteGPU.Desktop.Services;
using Microsoft.AspNetCore.SignalR;
using TypedSignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record ProviderReading(Guid Id, string? Connection, DateTime? Stamp, double? Tops, long FreeVideo,
        string? Profile);

    private static readonly Func<AppDbContext, string, string, CancellationToken, Task<ProviderReading?>> ReadOffer =
        EF.CompileAsyncQuery((AppDbContext context, string owner, string identifier, CancellationToken ct) =>
            context.Devices.TagWith("Test.DesktopOffer")
                .Where(d => d.ProviderUserId == owner && d.DeviceIdentifier == identifier && d.IsConnected)
                .Select(d => new ProviderReading(d.Id, d.LastConnectionId, d.CapabilitiesMeasuredAtUtc, d.ComputeTops,
                    d.AvailableVideoMemoryBytes, d.HardwareCapabilitiesJson)).SingleOrDefault());

    private async Task DesktopRenewalAsync(AppDbContext db, Uri host)
    {
        const string identifier = "desktop-measurements";
        await using var connection = CreateClient(host, Provider, identifier);
        await connection.StartAsync(_ct);
        var hub = connection.CreateHubProxy<ITaskHub>(_ct);
        var access = new SharingSession();
        access.OnIdentityChanged(true);
        var calibration = database.Clock.GetUtcNow().AddMinutes(-15);
        long Generation() => access.Read(calibration).Generation;
        Require(access.Enable(Generation(), false));
        var cpu = Hardware(tops: 1) with
        {
            Measurements = new() { MetricsVersion = 2, Timestamp = calibration, CalibratedAt = calibration }
        };
        cpu = cpu with { Engines = Present(cpu.Engines) with { AcceleratorsAllowed = true } };
        var dual = Hardware(execution: "gpu", language: true) with
        {
            Measurements = cpu.Measurements, AutomaticOnnx = true, GpuEstimatedTops = 11,
            NpuName = "NPU", NpuVerified = true, NpuEstimatedTops = 16
        };
        await RejectInvalidTimingsAsync(hub, dual);
        Require(await ReadOffer(db, Provider, identifier, _ct) == null);
        ProviderOffer? published = null;
        ProviderReading? last = null;
        int qualifications = 0;
        async Task PublishAsync(HardwareCapabilitiesDto profile, long? adapter, int expected)
        {
            var next = new ProviderOffer(profile, adapter);
            long generation = Generation();
            await next.PublishAsync(hub, published, () => Generation() == generation, (raw, _) =>
            {
                qualifications++;
                var timings = new OnnxTimingsDto([SampleTiming("MatMul", 4_000_000)],
                    raw.Engines?.GpuVerified == true ? [SampleTiming("MatMul", 20_000)] : [],
                    raw.NpuVerified ? [SampleTiming("MatMul", 40_000)] : []);
                return Task.FromResult(raw with { Engines = Present(raw.Engines) with { OnnxTimings = timings } });
            }, _ct);
            Require(qualifications == expected);
            var row = Present(await ReadOffer(db, Provider, identifier, _ct));
            Require(row.Connection == connection.ConnectionId && row.Stamp != null &&
                (last == null || last.Id == row.Id && last.Stamp < row.Stamp));
            var live = Present(LiveWorkers.CapabilitiesFor(row.Id, Provider, row.Connection));
            var stored = Present(System.Text.Json.JsonSerializer.Deserialize<HardwareCapabilitiesDto>(
                Present(row.Profile), System.Text.Json.JsonSerializerOptions.Web));
            foreach (var copy in new[] { live, stored })
            {
                Require(copy.Engines?.ProjectionTimings == profile.Engines?.ProjectionTimings);
                var timings = Present(copy.Engines?.OnnxTimings);
                Require(timings.Valid && timings.Cpu is [{ Operation: "MatMul", LargeRun: 4_000_000 }] &&
                    (profile.Engines?.GpuVerified == true ? timings.Gpu is [{ LargeRun: 20_000 }] : timings.Gpu.Length == 0) &&
                    (profile.NpuVerified ? timings.Npu is [{ LargeRun: 40_000 }] : timings.Npu.Length == 0));
            }
            Require(live.PersonalOnly == profile.PersonalOnly && live.ExecutionProvider == profile.ExecutionProvider &&
                live.GpuEstimatedTops == profile.GpuEstimatedTops && live.NpuVerified == profile.NpuVerified &&
                live.Engines?.AcceleratorsAllowed == profile.Engines?.AcceleratorsAllowed &&
                row.Tops == (profile.ExecutionProvider == "gpu" ? profile.GpuEstimatedTops :
                    profile.ExecutionProvider == "npu" ? profile.NpuEstimatedTops : profile.CpuEstimatedTops) &&
                row.FreeVideo == profile.AvailableVideoMemoryBytes);
            last = row;
            published = next;
        }

        await PublishAsync(cpu, null, 1);
        await PublishAsync(dual, 77, 2);
        var decoded = dual with { Engines = Present(dual.Engines) with
            { ProjectionTimings = new(4, 512, 16, QuickProjection, SlowProjection, Single) } };
        // Native observations refresh the next offer but do not invalidate ONNX calibration.
        await PublishAsync(decoded, 77, 2);
        // The hub intentionally accepts at most one capacity report per 15 seconds.
        // Verify equality without consuming the report exercised by the next step.
        Require(!new ProviderOffer(decoded, 77).NeedsRegistration(published));
        await PublishAsync(dual, 77, 2);
        // Free memory and transfer measurements must not retrigger the expensive qualification.
        await PublishAsync(dual with { AvailableVideoMemoryBytes = GiB, NetworkUploadMbps = 12,
            Measurements = Present(dual.Measurements) with { Timestamp = calibration.AddSeconds(1) } }, 77, 2);
        await PublishAsync(dual with { GpuEstimatedTops = 13 }, 77, 3);
        await PublishAsync(dual with { GpuEstimatedTops = 13 }, 82, 4);
        await PublishAsync(dual with { GpuEstimatedTops = 13, Measurements = Present(dual.Measurements) with
            { CalibratedAt = calibration.AddMinutes(15), Timestamp = calibration.AddMinutes(15) } }, 82, 5);
        var onlyNpu = Hardware(execution: "npu") with { AutomaticOnnx = true, NpuEstimatedTops = 16 };
        await PublishAsync(onlyNpu, null, 6);
        await PublishAsync(cpu, null, 7);

        long active = Generation();
        var candidate = new ProviderOffer(dual, 83);
        await ThrowsAsync<OperationCanceledException>(() => candidate.PublishAsync(hub, published,
            () => Generation() == active, (raw, _) =>
            {
                access.Pause();
                return Task.FromResult(raw);
            }, _ct));
        Require(last == await ReadOffer(db, Provider, identifier, _ct));
        await PublishAsync(Hardware(tops: 1) with { PersonalOnly = true }, null, 8);
        await connection.StopAsync(_ct);
        Console.WriteLine("PASS desktop V6 profile renewal on one SignalR connection, rates, GPU/NPU loss, CPU only, owner veto.");
    }

    private async Task RejectInvalidTimingsAsync(ITaskHub hub, HardwareCapabilitiesDto dual)
    {
        var sample = SampleTiming("MatMul", 20_000);
        var timings = new OnnxTimingsDto([sample], [sample], [sample]);
        var engines = Present(dual.Engines) with { OnnxTimings = timings };
        var ready = dual with { Engines = engines };
        Require(WorkerRegistration.IsCurrent(ready));
        foreach (var invalid in new[]
        {
            timings with { Cpu = [] }, timings with { Gpu = null! }, timings with { Npu = null! },
            timings with { Cpu = [sample, sample] }, timings with { Gpu = [sample, sample] },
            timings with { Npu = [sample, sample] }, timings with { Cpu = new KernelTiming[6] },
            timings with { Cpu = [sample with { Operation = "Unsupported" }] },
            timings with { Gpu = [sample with { SmallWork = 0 }] },
            timings with { Npu = [sample with { SmallWork = sample.LargeWork }] },
            timings with { Cpu = [sample with { Setup = -1 }] },
            timings with { Gpu = [sample with { Dispatch = sample.SmallRun }] },
            timings with { Npu = [sample with { LargeRun = long.MaxValue }] },
            timings with { Gpu = [sample with { CopyPerByte = double.NaN }] },
            timings with { Cpu = [sample with { CopyPerByte = double.PositiveInfinity }] }
        })
            Require(!invalid.Valid && !WorkerRegistration.IsCurrent(ready with
                { Engines = engines with { OnnxTimings = invalid } }));
        foreach (var invalid in new[]
        {
            ready with { CpuEstimatedTops = 0 }, ready with { GpuEstimatedTops = null },
            ready with { NpuEstimatedTops = 0 }, ready with { NpuVerified = false },
            ready with { DeviceKind = ClientDeviceKind.Phone, OperatingSystem = DeviceOperatingSystem.Android },
            ready with { AutomaticOnnx = false }, ready with { Engines = engines with { OnnxInference = false } },
            ready with { Engines = engines with { AcceleratorsAllowed = false } },
            ready with { Engines = engines with { GpuVerified = false } },
            ready with { Engines = engines with { OnnxTimings = timings with { Gpu = [sample, sample] } } },
            ready with { Engines = engines with { OnnxTimings = timings with { Npu = [sample with { Setup = -1 }] } } }
        })
        {
            await ThrowsAsync<ArgumentException>(() => hub.RegisterWorkerAsync(invalid));
            await ThrowsAsync<HubException>(() => hub.JoinProfiledTasks(invalid));
        }
        Console.WriteLine("PASS ONNX timing bounds, distinct families, measurements, processor permissions and SignalR validation.");
    }
}
