using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using InfiniteGPU.Desktop.Services;
using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private int _consentOpen;

    private Task<JsonNode?> ReadSharingAsync(JsonNode? _)
    {
        var status = _backgroundWorkService.SharingStatus;
        JsonNode node = new JsonObject
        {
            ["signedIn"] = status.SignedIn, ["enabled"] = status.Enabled,
            ["connected"] = status.Enabled && _backgroundWorkService.IsConnected,
            ["direct"] = status.Direct, ["completedLastHour"] = status.LastHour
        };
        return Task.FromResult<JsonNode?>(node);
    }

    private async Task<JsonNode?> ChangeSharingAsync(JsonNode? input)
    {
        if (input?["enabled"] is not JsonValue request || !request.TryGetValue<bool>(out var enabled))
            throw new ArgumentException("Expected a sharing preference.");
        if (!enabled)
        {
            await _backgroundWorkService.StopAsync();
            return await ReadSharingAsync(null);
        }
        var state = _backgroundWorkService.SharingStatus;
        if (_shutdown != null || state.Enabled || !state.SignedIn || Interlocked.Exchange(ref _consentOpen, 1) != 0)
            return await ReadSharingAsync(null);
        try
        {
            if (!DispatcherQueue.HasThreadAccess)
                throw new InvalidOperationException("Sharing can only be confirmed in the desktop window.");
            var direct = new CheckBox
            {
                Content = new TextBlock { Text = "Allow direct connections to other providers", TextWrapping = TextWrapping.Wrap },
                IsChecked = false
            };
            var dialog = new ContentDialog
            {
                XamlRoot = AppWebView.XamlRoot, Title = "Share this PC?",
                PrimaryButtonText = "Start sharing", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "InfiniteGPU will run jobs for other people on this PC. Jobs use processing power, memory, storage, electricity and network data. Earnings depend on completed work.",
                            TextWrapping = TextWrapping.Wrap
                        },
                        new TextBlock
                        {
                            Text = "Sharing continues in the system tray when you close the window. Pause here or quit from the tray to stop. Signing out or restarting the app resets your choice.",
                            TextWrapping = TextWrapping.Wrap
                        },
                        direct,
                        new TextBlock
                        {
                            Text = "Direct connections can reduce transfer time. Other providers and the configured network discovery service can see your IP address.",
                            TextWrapping = TextWrapping.Wrap, Opacity = 0.8, FontSize = 12
                        }
                    }
                }
            };
            var offer = _backgroundWorkService.LargerOffer(HardwareMetricsService.GetStorageInfo().FreeGb);
            CheckBox? expanded = null;
            if (offer != null)
            {
                expanded = new CheckBox
                {
                    Content = new TextBlock
                    {
                        Text = $"Allow larger language models this session (up to {offer.MemoryMiB / 1024d:0.#} GiB RAM, " +
                               $"{offer.CacheMiB / 1024d:0.#} GiB disk cache and {offer.Threads} CPU threads).",
                        TextWrapping = TextWrapping.Wrap
                    },
                    IsChecked = false
                };
                ((StackPanel)dialog.Content).Children.Insert(2, expanded);
            }
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && _shutdown == null)
                await _backgroundWorkService.StartSharingAsync(state.Generation, direct.IsChecked == true,
                    expanded?.IsChecked == true ? offer : null);
            return await ReadSharingAsync(null);
        }
        finally { Volatile.Write(ref _consentOpen, 0); }
    }
}
