using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using InfiniteGPU.Desktop.Constants;
using InfiniteGPU.Desktop.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Resources;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;
using WinRT.Interop;

namespace InfiniteGPU.Desktop
{
    public sealed partial class MainWindow : Window
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        // P/Invoke for setting minimum window size
        [DllImport("user32.dll")]
        private static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);

        [DllImport("user32.dll")]
        private static extern bool EnableMenuItem(IntPtr hMenu, uint uIDEnableItem, uint uEnable);

        private const uint MF_BYCOMMAND = 0x00000000;
        private const uint MF_ENABLED = 0x00000000;
        private const uint SC_MINIMIZE = 0xF020;

        private const int WM_GETMINMAXINFO = 0x0024;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll")]
        private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const int GWL_WNDPROC = -4;

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        private static WndProcDelegate? _wndProcDelegate;
        private static IntPtr _oldWndProc = IntPtr.Zero;
        private static int _minWidth = 420;
        private static int _minHeight = 300;

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                info.ptMinTrackSize.x = _minWidth;
                info.ptMinTrackSize.y = _minHeight;
                Marshal.StructureToPtr(info, lParam, true);
            }

            return CallWindowProc(_oldWndProc, hWnd, msg, wParam, lParam);
        }

        private static void SetWindowMinSize(IntPtr hwnd, int minWidth, int minHeight)
        {
            _minWidth = minWidth;
            _minHeight = minHeight;
            _wndProcDelegate = WndProc;
            _oldWndProc = SetWindowLongPtr(hwnd, GWL_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
        }

        private readonly bool _isDevelopment;
        private readonly OnnxRuntimeService _onnxRuntimeService;
        private readonly OnnxParsingService _onnxParsingService;
        private readonly HardwareMetricsService _hardwareMetricsService;
        private readonly WebViewCommunicationService _webViewBridge;
        private readonly BackgroundWorkService _backgroundWorkService;
        private readonly DeviceIdentifierService _deviceIdentifierService;
        private bool _runtimeReady;
        private bool _bridgeReady;
        private bool _bridgeHandlersRegistered;
        private Uri? _pendingDeepLinkUri;
        private AppWindow? _appWindow;
        private Task? _shutdown;
        private CancellationTokenSource? _pendingTrayClose;
        // Native file picker and signed update confirmation must remain mutually exclusive.
        private int _consentOpen;
        private bool _isShuttingDown;
        private bool _isDarkTheme;

        public MainWindow(
            OnnxRuntimeService onnxRuntimeService,
            OnnxParsingService onnxParsingService,
            HardwareMetricsService hardwareMetricsService,
            WebViewCommunicationService webViewCommunicationService,
            BackgroundWorkService backgroundWorkService,
            DeviceIdentifierService deviceIdentifierService)
        {
            _onnxRuntimeService = onnxRuntimeService ?? throw new ArgumentNullException(nameof(onnxRuntimeService));
            _onnxParsingService = onnxParsingService ?? throw new ArgumentNullException(nameof(onnxParsingService));
            _hardwareMetricsService = hardwareMetricsService ?? throw new ArgumentNullException(nameof(hardwareMetricsService));
            _webViewBridge = webViewCommunicationService ?? throw new ArgumentNullException(nameof(webViewCommunicationService));
            _backgroundWorkService = backgroundWorkService ?? throw new ArgumentNullException(nameof(backgroundWorkService));
            _deviceIdentifierService = deviceIdentifierService ?? throw new ArgumentNullException(nameof(deviceIdentifierService));

            InitializeComponent();
#if INFINITEGPU_LOCAL_PREVIEW
            Title = "InfiniteGPU · Local";
            AppTrayIcon.ToolTipText = Title;
#endif
            _isDevelopment = DetermineIsDevelopment();
            _isDarkTheme = DetectSystemTheme(); // Default to system theme
            PrepareAppAsync();
        }

        public AppWindow? GetAppWindow() => _appWindow;

        private static bool DetectSystemTheme()
        {
            // Detect system theme preference
            var uiSettings = new Windows.UI.ViewManagement.UISettings();
            var foreground = uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground);
            
            // If foreground is white-ish, system is in dark mode
            // If foreground is black-ish, system is in light mode
            return (foreground.R + foreground.G + foreground.B) > 382; // 382 = 127.5 * 3 (midpoint)
        }


        private async void PrepareAppAsync()
        {
            ConfigureTitleBar();
            ConfigureTrayMenu();
            SetLoadingState(
                true,
                "Initializing local inference runtime...",
                "Checking installed accelerators."
            );

            _runtimeReady = await _onnxRuntimeService.InitializeOnnxRuntimeAsync();
            if (_isShuttingDown) return;

            if (!_runtimeReady)
            {
                SetLoadingState(
                    true,
                    "Local inference unavailable",
                    "Restart the Windows app or repair the installation. You can still manage your requests."
                );

                await Task.Delay(2400);
                if (_isShuttingDown) return;
            }

            SetLoadingState(false);
            await NotifyFrontendRuntimeStateAsync();

            if (_isShuttingDown) return;
            ConfigureKeyboardAccelerators();
            InitializeWebView();
        }

        private async void InitializeWebView()
        {
            AppWebView.CoreWebView2Initialized += OnCoreWebView2InitializationCompleted;
            AppWebView.NavigationCompleted += OnNavigationCompleted;
            AppWebView.NavigationStarting += OnNavigationStarting;

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var appFolder = Path.Combine(localAppData, Constants.Constants.ProfileDirectory);
            var cachePath = Path.Combine(appFolder, "WebViewCache");

            if (!_isDevelopment)
            {
                var signup = await Task.Run(() => InstallerAttribution.FirstLaunch(appFolder, Constants.Constants.FrontendUri));
                if (_isShuttingDown) return;
                _pendingDeepLinkUri ??= signup;
            }

            var env = await CoreWebView2Environment.CreateWithOptionsAsync(
                browserExecutableFolder: null,
                userDataFolder: cachePath,
                options: new CoreWebView2EnvironmentOptions());

            if (_isShuttingDown) return;
            try { await AppWebView.EnsureCoreWebView2Async(env); }
            catch (Exception) when (_isShuttingDown) { }
        }

        private async void OnCoreWebView2InitializationCompleted(WebView2 sender, CoreWebView2InitializedEventArgs args)
        {
            if (_isShuttingDown || sender.CoreWebView2 is not { } core) return;
            core.Settings.AreDevToolsEnabled = _isDevelopment;
            core.Settings.AreDefaultContextMenusEnabled = _isDevelopment;

            if (!_isDevelopment)
            {
                const string disableContextMenuScript = @"
                    window.addEventListener('contextmenu', (event) => event.preventDefault(), true);
                ";
                _ = core.AddScriptToExecuteOnDocumentCreatedAsync(disableContextMenuScript);
            }
            else
            {
                core.Settings.AreDefaultScriptDialogsEnabled = true;
            }

            // Register navigation failed event
            core.NavigationCompleted += OnCoreNavigationCompleted;

            await ConfigureBridgeAsync();

            if (!_isShuttingDown) NavigateToFrontend();
        }

        private void SetLoadingState(bool isVisible, string? headline = null, string? subtitle = null)
        {
            if (LoadingOverlay is null)
            {
                return;
            }

            LoadingOverlay.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;

            if (LoadingStatusText is not null && !string.IsNullOrWhiteSpace(headline))
            {
                LoadingStatusText.Text = headline;
            }

            if (LoadingSubtitleText is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(subtitle))
            {
                LoadingSubtitleText.Visibility = Visibility.Collapsed;
                LoadingSubtitleText.Text = string.Empty;
            }
            else
            {
                LoadingSubtitleText.Visibility = Visibility.Visible;
                LoadingSubtitleText.Text = subtitle;
            }
        }

        private void ConfigureTitleBar()
        {
            ExtendsContentIntoTitleBar = true;

            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);

            if (_appWindow is null)
            {
                _appWindow = AppWindow.GetFromWindowId(windowId);
                _appWindow.Closing += OnAppWindowClosing;
                _appWindow.Changed += OnAppWindowChanged;
            }
 
            _appWindow.Resize(new Windows.Graphics.SizeInt32(1450, 850));

            if (!AppWindowTitleBar.IsCustomizationSupported() || _appWindow is null)
            {
                return;
            }

            // Set window icon
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "logo-blue.ico");
            if (File.Exists(iconPath))
            {
                _appWindow.SetIcon(iconPath);
            }

            var titleBar = _appWindow.TitleBar;
            titleBar.ExtendsContentIntoTitleBar = true;

            ApplyTheme(_isDarkTheme);

            // Set minimum window size
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsMinimizable = true;
                presenter.IsMaximizable = true;
                presenter.IsResizable = true;

                var minSize = new Windows.Graphics.SizeInt32(420, 0);
                presenter.SetBorderAndTitleBar(true, true);
                SetWindowMinSize(hwnd, 420, 300);
            }
        }

        private void NavigateToFrontend()
        {
            // If a deep link URI was queued before the WebView was ready, use it instead
            var targetUri = _pendingDeepLinkUri ?? Constants.Constants.FrontendUri;
            _pendingDeepLinkUri = null;

            if (AppWebView.Source != targetUri)
            {
                AppWebView.Source = targetUri;
            }
            else
            {
                AppWebView.Reload();
            }
        }

        private void OnNavigationStarting(WebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            ResetToolSession(null);
            CancelGraphImport();
            _pythonSessions?.DiscardReview();
            // Track navigation attempts and show loading overlay
            Debug.WriteLine("WebView navigation starting.");
            SetLoadingState(true, "Loading...", "Connecting to the application interface.");
        }

        private void OnNavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            // Hide loading overlay when navigation completes successfully
            if (args.IsSuccess)
            {
                SetLoadingState(false);
            }

            _ = NotifyFrontendRuntimeStateAsync();
        }

        private void OnCoreNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            {
                Debug.WriteLine($"Navigation failed with error: {args.WebErrorStatus}");
                ShowErrorPage();
            }
        }

        private void ShowErrorPage()
        {
            try
            {
                var errorPagePath = Path.Combine(AppContext.BaseDirectory, "Assets", "ErrorPage.html");

                if (File.Exists(errorPagePath))
                {
                    var errorPageUri = new Uri($"file:///{errorPagePath.Replace("\\", "/")}");
                    AppWebView.Source = errorPageUri;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to show error page with {ex.GetType().Name}.");
            }
        }

        private async Task ConfigureBridgeAsync()
        {
            try
            {
                await _webViewBridge.AttachAsync(AppWebView);
                RegisterBridgeHandlers();
                _bridgeReady = true;
                await NotifyFrontendRuntimeStateAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to configure WebView bridge with {ex.GetType().Name}.");
            }
        }

        private void RegisterBridgeHandlers()
        {
            if (_bridgeHandlersRegistered)
            {
                return;
            }

            _webViewBridge.RegisterEventHandler("frontend:ready", OnFrontendReadyAsync);
            _webViewBridge.RegisterEventHandler("frontend:requestRuntimeState", OnFrontendRequestRuntimeStateAsync);
            _webViewBridge.RegisterMethod("auth:setToken", OnAuthSentToken);
            RegisterToolMethods();
            _webViewBridge.RegisterMethod("provider:getSharing", ReadSharingAsync);
            _webViewBridge.RegisterMethod("provider:setSharing", ChangeSharingAsync);
            _webViewBridge.RegisterMethod("runtime:getState", HandleRuntimeGetStateAsync);
            _webViewBridge.RegisterMethodWithObjects("runtime:parseOnnxModel", HandleRuntimeParseOnnxModelAsync);
            _webViewBridge.RegisterMethodWithObjects("runtime:prepareTraining", HandlePrepareTrainingAsync);
            _webViewBridge.RegisterMethod("runtime:importOnnx", ImportGraphAsync);
            _webViewBridge.RegisterMethod("runtime:decodeText", DecodeTextAsync);
            _webViewBridge.RegisterMethodWithObjects("runtime:importMediaGraph", ImportMediaGraphAsync);
            _webViewBridge.RegisterMethod("runtime:localModule", HandleLocalModuleAsync);
            RegisterPythonSessions();
            _webViewBridge.RegisterMethod("runtime:prepareHubTraining", PrepareHubTrainingAsync);
            _webViewBridge.RegisterMethod("runtime:prepareModuleTraining", PrepareModuleTrainingAsync);
            _webViewBridge.RegisterEventHandler("runtime:cancelImport", CancelImportAsync);
            _webViewBridge.RegisterMethod("app:getVersion", HandleAppGetVersionAsync);
            RegisterDownloads();
            _webViewBridge.RegisterMethod("hardware:getMetrics", HandleHardwareGetMetricsAsync);
            _webViewBridge.RegisterMethod("device:getIdentifier", HandleDeviceGetIdentifierAsync);
            _webViewBridge.RegisterMethod("OpenStripeConnect", OpenStripeConnectAsync);
            _webViewBridge.RegisterEventHandler("error:retry", OnErrorRetryAsync);
            _webViewBridge.RegisterEventHandler("error:close", OnErrorCloseAsync);
            _webViewBridge.RegisterEventHandler("app:changeTheme", OnThemeChangeAsync);

            _bridgeHandlersRegistered = true;
        }

        private static async Task<JsonNode?> OpenStripeConnectAsync(JsonNode? payload)
        {
            if (payload is not JsonObject data || data["url"] is not JsonValue value ||
                !value.TryGetValue<string>(out var address) || BridgeOrigin.StripeDestination(address) is not { } target)
                return JsonValue.Create(false);
            try { return JsonValue.Create(await Launcher.LaunchUriAsync(target)); }
            catch (Exception)
            {
                // Account links are short-lived credentials. Keep launch errors and URLs out of logs.
                return JsonValue.Create(false);
            }
        }

        private async Task<JsonNode?> OnAuthSentToken(JsonNode? payload)
        {
            string? authToken = null;
            if (payload is not JsonObject data || !data.TryGetPropertyValue("token", out var value) ||
                value != null && (value is not JsonValue serialized || !serialized.TryGetValue<string>(out authToken)))
                return JsonValue.Create(false);
            if (_isShuttingDown || !DispatcherQueue.HasThreadAccess) return JsonValue.Create(false);
            ResetToolSession(authToken);
            await PythonTasks.UpdateAccountAsync(authToken);
            return JsonValue.Create(true);
        }

        private Task<JsonNode?> HandleRuntimeGetStateAsync(JsonNode? payload)
        {
            var result = new JsonObject
            {
                ["isDevelopment"] = _isDevelopment,
                ["runtimeReady"] = _runtimeReady,
                ["timestamp"] = DateTimeOffset.UtcNow
            };

            return Task.FromResult<JsonNode?>(result);
        }

        // A string from web content must never grant access to a local file.
        private static string SelectedModel(IReadOnlyList<object> additionalObjects)
        {
            if (additionalObjects is not [CoreWebView2File file] || string.IsNullOrWhiteSpace(file.Path) ||
                !File.Exists(file.Path))
                throw new ArgumentException("Choose a local ONNX model.");
            return file.Path;
        }

        private async Task<JsonNode?> HandleRuntimeParseOnnxModelAsync(JsonNode? payload, IReadOnlyList<object> additionalObjects)
        {
            string filePath = SelectedModel(additionalObjects);
            bool parameters = payload?["listParameters"]?.GetValue<bool>() == true;
            bool training = !parameters && payload?["training"]?.GetValue<bool>() == true;
            // Read only the graph signature off the UI thread. Keep WebView2 objects on their owning thread.
            return await Task.Run(() =>
            {
                try
                {
                    var signature = _onnxParsingService.GetInputOutputNames(filePath, selfContained: parameters,
                        listParameters: parameters, training: training);
                    return System.Text.Json.JsonSerializer.SerializeToNode(signature);
                }
                catch (UnsupportedOnnxPortException error)
                {
                    return new JsonObject { ["code"] = "unsupported_onnx_port", ["error"] = error.Message };
                }
            });
        }

        private Task<JsonNode?> HandleAppGetVersionAsync(JsonNode? payload)
        {
            var entryAssembly = Assembly.GetEntryAssembly();
            var version = entryAssembly?.GetName().Version?.ToString() ?? "0.0.0";

            var result = new JsonObject
            {
                ["version"] = version,
                ["bridgeVersion"] = 1,
                ["bridgeMethods"] = System.Text.Json.JsonSerializer.SerializeToNode(
                    InfiniteGPU.ClientBridge.BridgeContract.Windows(Version.Parse(version), _backgroundUpdates,
                        PythonTasks.Available).BridgeMethods),
                ["deviceKind"] = "desktop",
                ["operatingSystem"] = "windows",
                ["nativeUpdates"] = _backgroundUpdates,
                ["backgroundUpdates"] = _backgroundUpdates,
                ["velopack"] = _backgroundUpdates,
                ["nativeFileSave"] = true
            };
            if (PythonTasks.Available) result["pythonDelegationVersion"] = 2;

            return Task.FromResult<JsonNode?>(result);
        }

        private async Task<JsonNode?> HandleHardwareGetMetricsAsync(JsonNode? payload)
        {
            var snapshot = await _hardwareMetricsService.CollectAsync();

            var result = new JsonObject
            {
                ["timestamp"] = DateTimeOffset.UtcNow,
                ["metricsVersion"] = 2,
                ["calibratedAt"] = snapshot.CalibratedAt,
                ["cpuCores"] = snapshot.Cpu.Cores,
                ["cpuFrequencyGhz"] = snapshot.Cpu.FrequencyGhz,
                ["cpuGflops"] = snapshot.Cpu.Gflops,
                ["gpuGflops"] = snapshot.Gpu.Gflops,
                ["videoMemoryBudgetGb"] = snapshot.Gpu.BudgetGb,
                ["videoMemoryAvailable"] = snapshot.Gpu.AvailableGb,
                ["gpuName"] = snapshot.Gpu.Name,
                ["gpuVendor"] = snapshot.Gpu.Vendor,
                ["memoryTotalGb"] = snapshot.Memory.TotalGb,
                ["memoryAvailableGb"] = snapshot.Memory.AvailableGb,
                ["networkDownlinkMbps"] = snapshot.Network.DownlinkMbps,
                ["networkUplinkMbps"] = snapshot.Network.UplinkMbps,
                ["networkLatencyMs"] = snapshot.Network.LatencyMs,
                ["storageFreeGb"] = snapshot.Storage.FreeGb,
                ["storageTotalGb"] = snapshot.Storage.TotalGb,
                ["hasNpu"] = snapshot.Npu != null,
                ["npuName"] = snapshot.Npu?.Name,
                ["npuProvider"] = snapshot.Npu?.Provider,
                ["npuGflops"] = snapshot.Npu?.Gflops
            };

            return result;
        }

        private async Task<JsonNode?> HandleDeviceGetIdentifierAsync(JsonNode? payload)
        {
            var identifier = await _deviceIdentifierService.GetOrCreateIdentifierAsync();

            var result = new JsonObject
            {
                ["identifier"] = identifier
            };

            return result;
        }

        private Task OnErrorRetryAsync(JsonNode? payload)
        {
            NavigateToFrontend();
            return Task.CompletedTask;
        }

        private Task OnErrorCloseAsync(JsonNode? payload)
        {
            DispatcherQueue.TryEnqueue(() => _ = PrepareForShutdownAsync());
            return Task.CompletedTask;
        }

        private Task OnThemeChangeAsync(JsonNode? payload)
        {
            if (payload is null)
            {
                return Task.CompletedTask;
            }

            var isDark = payload["isDark"]?.GetValue<bool>() ?? true;
            
            DispatcherQueue.TryEnqueue(() =>
            {
                ApplyTheme(isDark);
            });

            return Task.CompletedTask;
        }

        private void ApplyTheme(bool isDark)
        {
            _isDarkTheme = isDark;

            if (_appWindow is null)
            {
                return;
            }

            var titleBar = _appWindow.TitleBar;
            if (!AppWindowTitleBar.IsCustomizationSupported())
            {
                return;
            }

            // Update Mica backdrop
            if (SystemBackdrop is MicaBackdrop mica)
            {
                mica.Kind = isDark 
                    ? Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base 
                    : Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt;
            }

            // Define colors based on theme
            var buttonForegroundColor = isDark
                ? Windows.UI.Color.FromArgb(255, 255, 255, 255)  
                : Windows.UI.Color.FromArgb(255, 0, 0, 0);       

            var buttonHoverBackgroundColor = isDark
                ? Windows.UI.Color.FromArgb(26, 255, 255, 255) 
                : Windows.UI.Color.FromArgb(26, 0, 0, 0);    

            var buttonPressedBackgroundColor = isDark
                ? Windows.UI.Color.FromArgb(51, 255, 255, 255)  
                : Windows.UI.Color.FromArgb(51, 0, 0, 0);     

            var closeButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(255, 232, 17, 35); 
            var closeButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(255, 241, 112, 122);

            // Apply button colors
            titleBar.ButtonForegroundColor = buttonForegroundColor;
            titleBar.ButtonInactiveForegroundColor = isDark
                ? Windows.UI.Color.FromArgb(128, 255, 255, 255) 
                : Windows.UI.Color.FromArgb(128, 0, 0, 0);    

            titleBar.ButtonHoverForegroundColor = buttonForegroundColor;
            titleBar.ButtonHoverBackgroundColor = buttonHoverBackgroundColor;

            titleBar.ButtonPressedForegroundColor = buttonForegroundColor;
            titleBar.ButtonPressedBackgroundColor = buttonPressedBackgroundColor;
        }

        private Task OnFrontendReadyAsync(JsonNode? payload)
        {
            DispatcherQueue.TryEnqueue(() => SetLoadingState(false));
            return NotifyFrontendRuntimeStateAsync();
        }

        private Task OnFrontendRequestRuntimeStateAsync(JsonNode? payload)
        {
            return NotifyFrontendRuntimeStateAsync();
        }

        private Task NotifyFrontendRuntimeStateAsync()
        {
            if (!_bridgeReady)
            {
                return Task.CompletedTask;
            }

            try
            {
                return _webViewBridge.DispatchEventAsync(
                    "desktop:runtimeState",
                    new
                    {
                        isDevelopment = _isDevelopment,
                        runtimeReady = _runtimeReady
                    });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to dispatch runtime state with {ex.GetType().Name}.");
                return Task.CompletedTask;
            }
        }

        private void ConfigureKeyboardAccelerators()
        {
            var f5Accelerator = new KeyboardAccelerator
            {
                Key = VirtualKey.F5
            };
            f5Accelerator.Invoked += OnReloadAcceleratorInvoked;
            AppWebView.KeyboardAccelerators.Add(f5Accelerator);

            if (!_isDevelopment)
            {
                return;
            }

            var f12Accelerator = new KeyboardAccelerator
            {
                Key = VirtualKey.F12
            };
            f12Accelerator.Invoked += OnDevToolsAcceleratorInvoked;
            AppWebView.KeyboardAccelerators.Add(f12Accelerator);

            var inspectAccelerator = new KeyboardAccelerator
            {
                Key = VirtualKey.I,
                Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
            };
            inspectAccelerator.Invoked += OnDevToolsAcceleratorInvoked;
            AppWebView.KeyboardAccelerators.Add(inspectAccelerator);
        }

        private void OnReloadAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            args.Handled = true;
            NavigateToFrontend();
        }

        private void OnDevToolsAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (!_isDevelopment || AppWebView.CoreWebView2 is not CoreWebView2 coreWebView2)
            {
                return;
            }

            coreWebView2.OpenDevToolsWindow();
            args.Handled = true;
        }

        private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            args.Cancel = true;
            if (_isShuttingDown) return;
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (_isShuttingDown || _pendingTrayClose != null) return;
                if (AppTrayIcon is not null)
                {
                    using var pending = new CancellationTokenSource();
                    _pendingTrayClose = pending;
                    try
                    {
                        sender.Hide();
                        if (await _backgroundWorkService.KeepInTrayAsync(pending.Token) ||
                            pending.IsCancellationRequested || _isShuttingDown || sender.IsVisible) return;
                    }
                    catch (OperationCanceledException) when (pending.IsCancellationRequested) { return; }
                    finally
                    {
                        if (_pendingTrayClose == pending) _pendingTrayClose = null;
                    }
                }
                await PrepareForShutdownAsync();
            });
        }

        private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidVisibilityChange) _tools?.SetForeground(sender.IsVisible);
            if (args.DidVisibilityChange && sender.IsVisible) CancelTrayClose();
        }

        private void CancelTrayClose()
        {
            var pending = _pendingTrayClose;
            _pendingTrayClose = null;
            pending?.Cancel();
        }

        // Without window activation the tray control may never receive Loaded.
        internal void StartInTray() => AppTrayIcon.ForceCreate(false);

        internal void BringToFront()
        {
            if (_isShuttingDown) return;
            CancelTrayClose();
            _appWindow?.Show();
            if (_appWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            Activate();
            SetForegroundWindow(WindowNative.GetWindowHandle(this));
        }

        internal void NavigateTo(Uri uri)
        {
            if (!_isShuttingDown && BridgeOrigin.ResetDestination(uri, Constants.Constants.FrontendUri) is { } targetUri)
            {
                // If the WebView bridge is ready, navigate immediately
                if (_bridgeReady && AppWebView?.CoreWebView2 != null)
                {
                    AppWebView.Source = targetUri;
                }
                else
                {
                    // Store for later — NavigateToFrontend() will pick it up
                    _pendingDeepLinkUri = targetUri;
                }
            }
        }

        // All three entry points run on the window dispatcher. Repeated clicks share the same shutdown.
        private Task PrepareForShutdownAsync(Action? restart = null) => _shutdown ??= ShutdownAsync(restart);

        private static bool DetermineIsDevelopment()
        {
#if DEBUG || INFINITEGPU_LOCAL_PREVIEW
            return true;
#else
            return false;
#endif
        }

        private void ConfigureTrayMenu()
        {
            var openCommand = new XamlUICommand();
            openCommand.ExecuteRequested += (_, _) => DispatcherQueue.TryEnqueue(BringToFront);
            AppTrayIcon.DoubleClickCommand = openCommand;

            if (!App.Current.Resources.TryGetValue("TrayMenu", out var menuResource) || menuResource is not MenuFlyout trayMenu)
            {
                return;
            }

            foreach (var menuItem in trayMenu.Items)
            {
                switch (menuItem)
                {
                    case MenuFlyoutItem { Tag: "TrayMenuOpen" } openItem:
                        openItem.Command = openCommand;
                        break;
                    case MenuFlyoutItem { Tag: "TrayMenuQuit" } quitItem:
                        quitItem.Click -= OnTrayIconQuitClick;
                        quitItem.Click += OnTrayIconQuitClick;
                        break;
                }
            }

            if (AppTrayIcon is not null && AppTrayIcon.ContextFlyout is null)
            {
                AppTrayIcon.ContextFlyout = trayMenu;
            }
        }

        private void DisposeTrayIcon()
        {
            if (AppTrayIcon is null)
            {
                return;
            }

            AppTrayIcon.Dispose();
            AppTrayIcon = null;
        }

        private async void OnTrayIconQuitClick(object sender, RoutedEventArgs e) => await PrepareForShutdownAsync();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

        private async Task ShutdownAsync(Action? restart)
        {
            _isShuttingDown = true;
            ResetToolSession(null);
            CancelGraphImport();
            CancelTrayClose();
            _bridgeReady = false;
            _bridgeHandlersRegistered = false;
            if (_pythonSessions != null) await _pythonSessions.ClearAsync();
            try { await StopDownloadsAsync(); }
            catch (Exception ex) { Debug.WriteLine($"Download shutdown failed with {ex.GetType().Name}."); }
            try
            {
                AppWebView.CoreWebView2Initialized -= OnCoreWebView2InitializationCompleted;
                AppWebView.NavigationCompleted -= OnNavigationCompleted;
                AppWebView.NavigationStarting -= OnNavigationStarting;
                if (AppWebView.CoreWebView2 is { } core)
                    core.NavigationCompleted -= OnCoreNavigationCompleted;
                _webViewBridge.Dispose();
            }
            catch (Exception ex) { Debug.WriteLine($"WebView shutdown failed with {ex.GetType().Name}."); }

            // StopAsync cancels the worker and joins its execution loop while the UI dispatcher is alive.
            try { await _backgroundWorkService.StopAsync().ConfigureAwait(true); }
            catch (Exception ex) { Debug.WriteLine($"Worker shutdown failed with {ex.GetType().Name}."); }
            try { DisposeTrayIcon(); }
            catch (Exception ex) { Debug.WriteLine($"Tray cleanup failed with {ex.GetType().Name}."); }

            if (_appWindow is not null)
            {
                _appWindow.Changed -= OnAppWindowChanged;
                _appWindow.Closing -= OnAppWindowClosing;
            }
            if (restart != null)
            {
                // ApplyUpdatesAndRestart exits the process immediately. Finish cleanup first.
                try
                {
                    if (App.Current is App app) await app.DisposeServicesAsync();
                    restart();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Update restart failed with {ex.GetType().Name}.");
                    MessageBoxW(IntPtr.Zero, "Could not start the update. Reopen InfiniteGPU and try again.",
                        "InfiniteGPU", 0x10);
                }
                finally { _restartLock?.Dispose(); }
            }
            try { Close(); } // App.OnWindowClosed disposes the service provider.
            catch (Exception) { App.Current.Exit(); }
        }
    }
}
