using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services;

public sealed partial class BackgroundWorkService
{
    private volatile SharingPreferences _preferences = new();
    private volatile SharingPreferencesFile? _preferencesFile;
    private sealed record VerifiedIdentity(string Account);
    internal SharingPreferences Preferences => _preferences;
    internal bool SharingAccountReady => _preferencesFile != null;

    internal SharingCapacity SharingCapacityNow()
    {
        var memory = _hardwareMetricsService.GetMemoryInfo();
        return SharingCapacity.Calculate(memory.TotalGb, memory.AvailableGb,
            HardwareMetricsService.GetStorageInfo().FreeGb, Environment.ProcessorCount, _settings.Language);
    }

    private long SharedMemory(double? free) =>
        Math.Min(_settings.SharingMemoryBytes, GigabytesToBytes(free * .75));

    private long SharedDisk(double? free) =>
        Math.Min((long)_preferences.CacheGiB << 30, GigabytesToBytes(free * .6));

    // Called with _transition held. Only a response from the authenticated backend can select a preference file.
    private async Task RestoreSharingAsync(string token)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_httpClient.BaseAddress!, "api/auth/session"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _httpClient.SendAsync(request, lifetime.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return;
            var account = await response.Content.ReadFromJsonAsync<VerifiedIdentity>(lifetime.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(account?.Account)) return;
            var root = _httpClient.BaseAddress!.IsLoopback
                ? Path.Combine(AppContext.BaseDirectory, "LocalDevelopment")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniteGPU");
            var device = await _deviceIdentifierService.GetOrCreateIdentifierAsync(lifetime.Token).ConfigureAwait(false);
            _preferencesFile = new SharingPreferencesFile(root, _httpClient.BaseAddress!.AbsoluteUri, account.Account, device);
            var saved = _preferencesFile.Read();
            _preferences = saved;
            if (saved.Enabled) BeginSharing(saved);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException
            or OperationCanceledException or InvalidOperationException)
        {
            // Missing authentication or an unreadable consent must never start the worker.
            _telemetryService.TrackException(new InvalidOperationException(ex.GetType().Name),
                new System.Collections.Generic.Dictionary<string, string> { ["context"] = "Restoring provider settings" });
        }
    }

    internal async Task RetrySharingIdentityAsync()
    {
        if (_preferencesFile == null && _authToken is { } current)
        {
            await _transition.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_authToken == current && _preferencesFile == null)
                    await RestoreSharingAsync(current).ConfigureAwait(false);
            }
            finally { _transition.Release(); }
        }
    }

    internal async Task ApplySharingAsync(long generation, SharingPreferences preference)
    {
        if (!preference.IsValid) throw new ArgumentOutOfRangeException(nameof(preference));
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = SharingStatus;
            if (_authToken == null || state.Generation != generation || _preferencesFile == null) return;
            if (preference.Enabled && !SharingCapacityNow().Ready)
                throw new InvalidOperationException("Free up memory and storage before sharing.");
            if (state.Enabled)
            {
                if (preference.Enabled && Volatile.Read(ref _executing) != 0)
                    throw new InvalidOperationException("Wait for this job to finish or pause sharing before changing limits.");
                _sharing.Pause();
                await StopWorkersAsync().ConfigureAwait(false);
            }
            // Explicit preferences from the app survive sign-out and process exit.
            _preferencesFile.Write(preference);
            _preferences = preference;
            if (preference.Enabled) BeginSharing(preference);
            else _sharing.Pause();
        }
        finally { _transition.Release(); }
    }

    private void BeginSharing(SharingPreferences saved)
    {
        var ready = TryApplySharingLimits(saved);
        if (_sharing.Enable(SharingStatus.Generation, saved.Direct)) StartWorkers(waitForCapacity: !ready);
    }

    private bool TryApplySharingLimits(SharingPreferences saved)
    {
        if (saved.AvailableLimits(SharingCapacityNow()) is not { } active) return false;
        _settings.Language.DirectConnections = active.Direct;
        _settings.SharingMemoryBytes = (long)active.RamGiB << 30;
        _settings.SharingThreads = active.Threads;
        _modelCacheService.UseBudget(active.OnnxMiB(_settings.MaxCacheMiB));
        _language.UseBudget(active.Language(_settings.MaxCacheMiB));
        _preferences = active;
        return true;
    }
}
