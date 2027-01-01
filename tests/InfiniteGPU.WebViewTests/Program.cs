using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.WebViewTests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? desktop = null;
        if (args is [.., "--client", var path])
        {
            desktop = path;
            args = args[..^2];
        }
        bool tools = args is ["--tools"] or ["--tools", _];
        if (!tools && args is not ([] or ["--catalog" or "--wan-request", _]))
        {
            Console.Error.WriteLine("Usage: InfiniteGPU.WebViewTests [--catalog <directory> | --wan-request <directory> | --tools [bundle]] [--client <InfiniteGPU.Desktop.dll>]");
            return 2;
        }
        string bundle = tools && args.Length == 2 ? args[1] : "frontend/dist";
        if (!File.Exists(Path.Combine(bundle, "index.html")))
            throw new InvalidOperationException("Run from the repository root with a built frontend bundle.");
        // Create only the HWND needed by WebView2. Do not show the form, take OS focus or send global keys.
        using var owner = new Form { ShowInTaskbar = false, ClientSize = new Size(1400, 900) };
        _ = owner.Handle;
        int result = 1;
        owner.BeginInvoke(new Action(async () =>
        {
            try { result = await RunAsync(owner, tools || args.Length == 0 ? null : args[1], desktop,
                args is ["--wan-request", _], tools, bundle); }
            catch (Exception error) { Console.Error.WriteLine($"Test harness failed ({error.GetType().Name})."); }
            finally { Application.ExitThread(); }
        }));
        Application.Run();
        return result;
    }

    private static async Task<int> RunAsync(Form owner, string? directory, string? desktop, bool wanRequest,
        bool tools, string bundle)
    {
        var proof = new Evidence { ClientPath = desktop, Runs = wanRequest ? [] : null,
            Tools = tools, Preview = tools && bundle != "frontend/dist" };
        var profile = Directory.CreateTempSubdirectory("InfiniteGPU-Selector-");
        try
        {
            var replay = directory == null ? null : CatalogReplay.Load(directory, proof);
            // Environment overrides of the SDK options could direct this process to another profile.
            foreach (string key in new[] { "USER_DATA_FOLDER", "ADDITIONAL_BROWSER_ARGUMENTS", "BROWSER_EXECUTABLE_FOLDER",
                "PIPE_FOR_SCRIPT_DEBUGGER", "RELEASE_CHANNEL_PREFERENCE", "RELEASE_CHANNELS", "CHANNEL_SEARCH_KIND" })
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_" + key)))
                    throw new SmokeFailure("Run the test without WebView2 process overrides.");
            var environment = await CoreWebView2Environment.CreateAsync(null, profile.FullName,
                new CoreWebView2EnvironmentOptions
                {
                    Language = "en-US", ExclusiveUserDataFolderAccess = true, AreBrowserExtensionsEnabled = false,
                    ReleaseChannels = CoreWebView2ReleaseChannels.Stable,
                    AllowSingleSignOnUsingOSPrimaryAccount = false,
                    AdditionalBrowserArguments = "--disable-background-networking --disable-component-update " +
                        "--disable-renderer-backgrounding --disable-background-timer-throttling --disable-gpu " +
                        "--disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion " +
                        "--host-resolver-rules=\"MAP * ~NOTFOUND\""
                });
            if (!Path.GetFullPath(environment.UserDataFolder).Equals(profile.FullName, StringComparison.OrdinalIgnoreCase))
                throw new SmokeFailure("WebView2 user data folder was overridden.");
            proof.Runtime = environment.BrowserVersionString;
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            var controller = await environment.CreateCoreWebView2ControllerAsync(owner.Handle, options);
            try
            {
                controller.Bounds = owner.ClientRectangle;
                controller.IsVisible = true;
                var core = controller.CoreWebView2;
                if (!core.Profile.IsInPrivateModeEnabled || owner.Visible)
                    throw new SmokeFailure("Expected a hidden in-private test host.");
                proof.Pass("Installed WebView2 runtime in an isolated hidden profile");
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.AreDefaultScriptDialogsEnabled = false;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                var requests = wanRequest ? new WanRequests(core, proof, replay!) : null;
                using var site = new OfflineSite(core, proof, replay, requests, bundle);
                var keyboard = new Keyboard(core, proof);
                await site.InstallAsync();
                await keyboard.InitializeAsync();
                core.Navigate(proof.Entry);
                var selector = new SelectorScenario(keyboard, site, proof);
                if (tools) await new ToolsScenario(core, keyboard, proof).RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
                else if (requests != null) await selector.RunWanAsync(requests).WaitAsync(TimeSpan.FromMinutes(4));
                else if (replay == null) await selector.RunAsync().WaitAsync(TimeSpan.FromSeconds(110));
                else await selector.RunCatalogAsync(replay).WaitAsync(TimeSpan.FromMinutes(15));
                site.CheckTraffic();
                if (owner.Visible) throw new SmokeFailure("The host became visible.");
            }
            finally
            {
                var shutdown = System.Diagnostics.Stopwatch.StartNew();
                controller.Close();
                try
                {
                    await exited.Task.WaitAsync(TimeSpan.FromSeconds(45));
                    Console.WriteLine($"WebView2 browser exited after {shutdown.ElapsedMilliseconds} ms.");
                }
                catch (TimeoutException)
                {
                    throw new SmokeFailure("The isolated WebView2 browser did not exit after closing its controller.");
                }
            }
        }
        catch (Exception error)
        {
            proof.Fail(error is SmokeFailure ? error.Message : $"{error.GetType().Name} (0x{error.HResult:X8})");
        }
        finally
        {
            proof.ProfileRemoved = await RemoveProfileAsync(profile);
            if (!proof.ProfileRemoved) proof.Fail("Could not remove the temporary WebView2 profile.");
            proof.Save(directory != null);
        }
        return proof.Failure == null ? 0 : 1;
    }

    private static async Task<bool> RemoveProfileAsync(DirectoryInfo profile)
    {
        // Only remove the directory created for this run, never an SDK-returned path.
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (profile.Parent?.FullName.Equals(parent, StringComparison.OrdinalIgnoreCase) != true ||
            !profile.Name.StartsWith("InfiniteGPU-Selector-", StringComparison.Ordinal)) return false;
        for (int attempt = 0; attempt < 20; ++attempt)
        {
            try
            {
                profile.Refresh();
                if (!profile.Exists) return true;
                if ((profile.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                profile.Delete(recursive: true);
                return true;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { await Task.Delay(150); }
        }
        return false;
    }
}
