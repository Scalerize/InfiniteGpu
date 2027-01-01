using System;
using System.IO;
using System.Threading;
using InfiniteGPU.Desktop.Services.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Velopack;
using Velopack.Locators;

namespace InfiniteGPU.Desktop;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ =>
            {
                WindowsPackage.Register();
                Services.InstallerAttribution.CaptureSetup(typeof(App).Assembly.GetName().Version!);
            })
            .OnAfterUpdateFastCallback(_ => WindowsPackage.Register())
            .OnBeforeUninstallFastCallback(_ => WindowsPackage.Unregister())
            .Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
    }
}

internal static class WindowsPackage
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Protocol = @"Software\Classes\infinitegpu";
    private const string Command = Protocol + @"\shell\open\command";
    private const string Name = "InfiniteGpu";
    // Match the Velopack shortcut. The root stub is named after the product title.
    private static string Launcher => Path.Combine(VelopackLocator.Current.AppContentDir!, "InfiniteGPU.Desktop.exe");
    private static string Tray => $"\"{Launcher}\" --tray";
    private static string Open => $"\"{Launcher}\" \"%1\"";
    internal static bool Installed => VelopackLocator.Current.AppId == "InfiniteGPU.Windows"
        && VelopackLocator.Current.CurrentlyInstalledVersion != null;
    internal static string Cache => Installed ? VelopackLocator.Current.PackagesDir! : Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "InfiniteGPU", "Updates", "stable");

    internal static void Register()
    {
        if (!Installed) return;
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        run.SetValue(Name, Tray);
        using var protocol = Registry.CurrentUser.CreateSubKey(Protocol);
        protocol.SetValue("URL Protocol", "");
        using var command = Registry.CurrentUser.CreateSubKey(Command);
        command.SetValue("", Open);
    }

    internal static void Unregister()
    {
        if (!Installed) return;
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (run?.GetValue(Name) as string == Tray) run.DeleteValue(Name, false);
        using var command = Registry.CurrentUser.OpenSubKey(Command);
        if (command?.GetValue("") as string == Open)
            Registry.CurrentUser.DeleteSubKeyTree(Protocol, false);
    }

    internal static Action PrepareRestart(ValidatedPackage package)
    {
        if (!Installed || !string.Equals(Path.GetDirectoryName(package.File.Path), Cache, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected update location.");
        var asset = VelopackAsset.FromNupkgNoChecksum(package.File.Path);
        if (asset.PackageId != VelopackLocator.Current.AppId ||
            asset.Version.ToString() != Version.Parse(package.Manifest.Version).ToString(3))
            throw new InvalidDataException("Unexpected update package.");
        var manager = new UpdateManager(ReleaseManifest.Feed.AbsoluteUri);
        return () => manager.ApplyUpdatesAndRestart(asset);
    }
}
