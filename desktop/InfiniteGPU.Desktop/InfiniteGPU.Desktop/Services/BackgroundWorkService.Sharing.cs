using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using TypedSignalR.Client;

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
#if INFINITEGPU_LOCAL_PREVIEW
            // The preview can move from one build directory to the next without
            // overwriting the public installation or resetting the user's choices.
            var root = Constants.Constants.PreviewRoot;
#else
            var root = _httpClient.BaseAddress!.IsLoopback
                ? Path.Combine(AppContext.BaseDirectory, "LocalDevelopment")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniteGPU");
#endif
            var device = await _deviceIdentifierService.GetOrCreateIdentifierAsync(lifetime.Token).ConfigureAwait(false);
            _preferencesFile = new SharingPreferencesFile(root, _httpClient.BaseAddress!.AbsoluteUri, account.Account, device);
            _modelCacheService.UseAccount(_httpClient.BaseAddress, account.Account);
            var saved = _preferencesFile.Read();
            _preferences = saved;
            BeginWork(saved);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException
            or OperationCanceledException or InvalidOperationException)
        {
            // Only a verified account can start a worker.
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
            if (preference.Enabled && Volatile.Read(ref _executing) != 0)
                throw new InvalidOperationException("Wait for this job to finish before changing limits.");

            _preferencesFile.Write(preference);
            _sharing.Pause();
            if (!preference.Enabled && Volatile.Read(ref _executing) == PersonalJob)
            {
                _preferences = preference;
                if (await KeepPersonalLeaseAsync().ConfigureAwait(false)) return;
            }
            await StopWorkersAsync().ConfigureAwait(false);
            _preferences = preference;
            BeginWork(preference);
        }
        finally { _transition.Release(); }
    }

    private async Task<bool> KeepPersonalLeaseAsync()
    {
        HubConnection? connection;
        lock (_syncRoot) connection = _hubConnection;
        if (connection?.State != HubConnectionState.Connected) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await connection.CreateHubProxy<ITaskHub>(timeout.Token).JoinPersonalTasks(null).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or
            IOException or Microsoft.AspNetCore.SignalR.HubException or HttpRequestException)
        {
            // Reconnect as a personal worker if the current session could not be updated.
            return false;
        }
    }

    private void BeginWork(SharingPreferences saved)
    {
        var ready = TryApplySharingLimits(saved);
        if (saved.Enabled && !_sharing.Enable(SharingStatus.Generation, saved.Direct)) return;
        StartWorkers(waitForCapacity: !ready);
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
