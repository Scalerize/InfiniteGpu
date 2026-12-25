using InfiniteGPU.Desktop.Services;
using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private sealed record SharingChange(bool Enabled, long Generation, SharingPreferences? Preferences);

    private async Task<JsonNode?> ReadSharingAsync(JsonNode? _)
    {
        await _backgroundWorkService.RetrySharingIdentityAsync();
        var status = _backgroundWorkService.SharingStatus;
        var current = _backgroundWorkService.Preferences;
        return new JsonObject
        {
            ["signedIn"] = status.SignedIn, ["enabled"] = status.Enabled, ["generation"] = status.Generation,
            ["connected"] = status.Enabled && _backgroundWorkService.IsConnected,
            ["direct"] = current.Direct, ["firstSetup"] = current.FirstSetup,
            ["completedLastHour"] = status.LastHour,
            ["ramGiB"] = current.RamGiB, ["cacheGiB"] = current.CacheGiB, ["threads"] = current.Threads,
            ["accelerators"] = current.Accelerators, ["minimumGrossHourly"] = current.MinimumGrossHourly,
            ["configured"] = _backgroundWorkService.SharingAccountReady,
            ["capacity"] = JsonSerializer.SerializeToNode(_backgroundWorkService.SharingCapacityNow(), JsonSerializerOptions.Web)
        };
    }

    private async Task<JsonNode?> ChangeSharingAsync(JsonNode? input)
    {
        if (_shutdown != null || input?["enabled"] is not JsonValue ||
            input["generation"] is not JsonValue || input.Deserialize<SharingChange>(JsonSerializerOptions.Web) is not { } change)
            throw new ArgumentException("Expected a sharing preference.");
        var state = _backgroundWorkService.SharingStatus;
        if (!state.SignedIn || state.Generation != change.Generation || !_backgroundWorkService.SharingAccountReady)
            throw new InvalidOperationException("Reopen the sharing settings for this account.");
        if (change.Enabled && change.Preferences == null)
            throw new ArgumentException("Select the resources to share.");
        var selected = (change.Preferences ?? _backgroundWorkService.Preferences) with { Enabled = change.Enabled };
        if (!selected.IsValid || change.Preferences != null && selected != selected.Fit(_backgroundWorkService.SharingCapacityNow()))
            throw new ArgumentException("These settings exceed current limits.");
        await _backgroundWorkService.ApplySharingAsync(state.Generation, selected);
        return await ReadSharingAsync(null);
    }
}
