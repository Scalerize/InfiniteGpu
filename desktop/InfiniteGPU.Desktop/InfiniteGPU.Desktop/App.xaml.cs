using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Desktop.Constants;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Updates;

namespace InfiniteGPU.Desktop
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(uint processId);

        private MainWindow? _window;
        private IServiceProvider? _serviceProvider;

        public static IServiceProvider Services =>
            (Current as App)?._serviceProvider ?? throw new InvalidOperationException("The service provider has not been initialized.");

        /// <summary>
        /// Initializes the singleton application object. This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override async void OnLaunched(LaunchActivatedEventArgs args)
        {
            if (Mutex.TryOpenExisting(UpdateHandoff.InstallGate, out var installing))
            {
                // A manual launch while MSI is replacing the app could pin old DLLs in memory.
                installing.Dispose();
                Exit();
                return;
            }
            var startInTray = Environment.GetCommandLineArgs() is [_, "--tray"];
            var mainInstance = AppInstance.FindOrRegisterForKey(Constants.Constants.SingleInstanceKey);
            if (!mainInstance.IsCurrent)
            {
                if (startInTray)
                {
                    Exit();
                    return;
                }

                try
                {
                    // Pass the shortcut's foreground permission to the window owner before redirecting.
                    AllowSetForegroundWindow(mainInstance.ProcessId);
                    await mainInstance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to redirect activation: {ex.Message}");
                }
                Exit();
                return;
            }

            var dispatcher = DispatcherQueue.GetForCurrentThread();
            mainInstance.Activated += (_, activation) => dispatcher.TryEnqueue(() =>
            {
                _window?.BringToFront();
                HandleProtocol(activation);
            });

            _serviceProvider = ConfigureServices();
            _window = _serviceProvider.GetRequiredService<MainWindow>();
            _window.Closed += OnWindowClosed;
            if (startInTray)
                _window.StartInTray();
            else
                _window.Activate();
            HandleProtocol(mainInstance.GetActivatedEventArgs());
        }

        private void HandleProtocol(AppActivationArguments args)
        {
            if (args.Kind == ExtendedActivationKind.Protocol &&
                args.Data is Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs protocol)
            {
                _window?.NavigateTo(protocol.Uri);
            }
        }

        private async void OnWindowClosed(object sender, WindowEventArgs args)
        {
            if (_window is not null)
            {
                _window.Closed -= OnWindowClosed;
            }

            if (_serviceProvider is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
                _serviceProvider = null;
            }
        }

        private static IServiceProvider ConfigureServices()
        {
            var services = new ServiceCollection();
            var settings = ExecutionSettings.Load();
#if INFINITEGPU_LOCAL_PREVIEW
            settings.PreviewRoot = Constants.Constants.PreviewRoot;
#endif
            services.AddSingleton(settings);
            services.AddSingleton<ArtifactClient>();
            services.AddSingleton<LanguageNodeClient>();

            services.AddSingleton<IProviderTelemetry, TelemetryService>();
            services.AddSingleton(_ => CreateHttpClient());
            services.AddSingleton<ModelCacheService>();
            services.AddSingleton<OnnxRuntimeService>();
            services.AddSingleton<OnnxParsingService>();
            services.AddSingleton<OnnxPartitionerService>();
            services.AddSingleton<OnnxModelCompilerService>();
            services.AddSingleton<OnnxSizeService>();
            services.AddSingleton<TransferMetrics>();
            services.AddSingleton<HardwareMetricsService>();
            services.AddSingleton<DeviceIdentifierService>();
            services.AddSingleton<WebViewCommunicationService>();
            services.AddSingleton<InputParsingService>();
            services.AddSingleton<OutputParsingService>();
            services.AddSingleton<IProviderIdentity>(sp => sp.GetRequiredService<DeviceIdentifierService>());
            services.AddSingleton<IProviderHardware>(sp => sp.GetRequiredService<HardwareMetricsService>());
            services.AddSingleton<BackgroundWorkService>();
            services.AddSingleton<TokenizerService>();
            services.AddSingleton<MainWindow>();

            return services.BuildServiceProvider();
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = false,
                UseCookies = false
            };

            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(2),
                BaseAddress = Constants.Constants.BackendBaseUri
            };
        }
    }
}
