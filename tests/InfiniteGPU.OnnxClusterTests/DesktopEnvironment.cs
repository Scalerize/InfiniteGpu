namespace InfiniteGPU.Desktop.Services;

using InfiniteGPU.Contracts.Models;

// The test supplies only host-specific observations. The same provider handles the entire lease.
internal sealed class DeviceIdentifierService(string name) : IProviderIdentity
{
    public Task<string> GetOrCreateIdentifierAsync(CancellationToken ct) => Task.FromResult(name);
}

internal sealed class HardwareMetricsService(bool constrained) : IProviderHardware
{
    public MemoryInfosDto GetMemoryInfo() => new(16, 12);
    public StorageInfosDto GetStorageInfo() => new(32, 64);

    public Task<HardwareMetricsSnapshot> CollectAsync(CancellationToken ct) =>
        // The constrained offer admits a 42.7 MiB graph but cannot materialize the complete 24 MiB projection twice.
        Task.FromResult(new HardwareMetricsSnapshot(new(4, null, 200), new(), constrained ? new(16, .8) : GetMemoryInfo(),
            null, GetStorageInfo(), new(100, 50, 5), DateTimeOffset.UtcNow));
}

internal sealed class TelemetryService : IProviderTelemetry
{
    public void TrackException(Exception exception, IDictionary<string, string>? properties)
    {
        string kind = exception is InvalidOperationException && exception.Message.All(char.IsLetter)
            ? exception.Message : exception.GetType().Name;
        var frame = new System.Diagnostics.StackTrace(exception, true).GetFrame(0);
        string? scope = properties?.TryGetValue("context", out var context) == true ? context : null;
        Console.Error.WriteLine($"Worker failure in {scope} ({kind}) " +
            $"at {frame?.GetMethod()?.Name}, source line {frame?.GetFileLineNumber()}.");
    }
}
