using System.Runtime.InteropServices;
using InfiniteGPU.Mobile.Bridge;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Peer;
using InfiniteGPU.Runtime;
using Microsoft.Maui.ApplicationModel.DataTransfer;

namespace InfiniteGPU.Mobile.Isolated;

/// <summary>Compiled only into com.scalerize.infinitegpu.isolated. No login, network, queue or billing.</summary>
internal sealed class ProofPanel : ScrollView
{
    private static readonly Color Ink = Color.FromArgb("#12284B");
    private static readonly Color Blue = Color.FromArgb("#124BBB");
    private readonly Button _start = new()
    {
        AutomationId = "RunLocalRegion", Text = "Tester le calcul local", BackgroundColor = Blue,
        TextColor = Colors.White, MinimumHeightRequest = 52, FontSize = 17, CornerRadius = 14
    };
    private readonly Button _copy = new()
    {
        Text = "Copier le résultat", TextColor = Blue, BackgroundColor = Color.FromArgb("#EAF1FF"),
        MinimumHeightRequest = 48, IsVisible = false
    };
    private readonly Button _open = new()
    {
        Text = "Ouvrir l’app de test", TextColor = Blue, BackgroundColor = Colors.Transparent, MinimumHeightRequest = 48
    };
    private readonly Label _result = new() { TextColor = Ink, FontSize = 15, LineHeight = 1.24 };
    private CancellationTokenSource? _active;
    private string? _directReport;

    internal ProofPanel(Action open)
    {
        BackgroundColor = Colors.White;
        Content = new VerticalStackLayout
        {
            Padding = new Thickness(24), Spacing = 16, MaximumWidthRequest = 560,
            Children =
            {
                new HorizontalStackLayout
                {
                    Spacing = 10, Children =
                    {
                        new Image { Source = "brandmark.png", WidthRequest = 48, HeightRequest = 32 },
                        new Label { Text = "InfiniteGPU", FontSize = 21, FontAttributes = FontAttributes.Bold,
                            TextColor = Blue, VerticalOptions = LayoutOptions.Center }
                    }
                },
                new Label { Text = "Calcul sur ce téléphone", FontSize = 26, FontAttributes = FontAttributes.Bold, TextColor = Ink },
                new Label { Text = "Vérifiez une convolution avec le moteur du téléphone. Le test reste ici, sans compte, partage ni crédit.",
                    FontSize = 16, TextColor = Color.FromArgb("#405470"), LineHeight = 1.22 },
                _start, _result, _copy, _open,
                new Label { Text = "La connexion à l’app nécessite le serveur de test. Utilisez uniquement un compte de test.",
                    FontSize = 13, TextColor = Color.FromArgb("#51637D") }
            }
        };
        _start.Clicked += Run;
        _open.Clicked += (_, _) => open();
        _copy.Clicked += async (_, _) =>
        {
            try { await Clipboard.Default.SetTextAsync(_result.Text + _directReport); _copy.Text = "Résultat copié"; }
            catch (Exception) { _copy.Text = "Réessayer la copie"; }
        };
    }

    internal void Suspend() => _active?.Cancel();

    private async void Run(object? sender, EventArgs args)
    {
        if (_active != null) return;
        using var source = _active = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _directReport = null;
        _start.IsEnabled = _open.IsEnabled = _copy.IsVisible = false;
        _result.Text = "Vérification des ressources et du moteur…";
        try
        {
            var budget = AndroidMetrics.ReadBudget();
            if (!budget.PermitsProbe)
            {
                _result.Text = "Gardez le téléphone déverrouillé et au frais, avec au moins 20 % de batterie. " +
                    "Désactivez l’économie d’énergie et fermez les applications inutilisées.";
                return;
            }
            var proof = await Task.Run(() => RegionProof.RunAsync(source.Token), source.Token);
            var metrics = await AndroidMetrics.ReadAsync(source.Token, detailed: true);
            _directReport = await Task.Run(CheckTransport, source.Token) + DescribeChains(metrics.MatrixChains);
            source.Token.ThrowIfCancellationRequested();
            var summary = metrics.Summary;
            _result.Text = $"Calcul CPU vérifié · {AppInfo.Current.VersionString} ({AppInfo.Current.BuildString})\n" +
                $"Android {Android.OS.Build.VERSION.Release} · {RuntimeInformation.ProcessArchitecture}\n" +
                $"Conv FP32 · {proof.Device.ToUpperInvariant()} · 1 thread\n" +
                $"Résultat exact [1, 0, −2, −3]\n" +
                $"Calcul {proof.CpuMs:F2} ms · parcours local {proof.TotalMs:F2} ms\n" +
                $"Graphe {proof.GraphBytes} o · tenseurs {proof.WorkingBytes} o · sortie NPY {proof.OutputBytes} o\n" +
                $"SHA-256 vérifié · {proof.Sha256[..16]}…\n" +
                $"GPU · {metrics.GpuName ?? "non vérifié"}\n" +
                "Aucun travail GPU ou NPU proposé au réseau.\n\n" +
                $"MatMul FP32 · 384 × 384 · GFLOP/s\n" +
                $"CPU · {Rate(summary.CpuGflops)}\n" +
                $"GPU · {Rate(summary.GpuGflops)}\n" +
                $"NPU · {Rate(summary.NpuVerified == true ? summary.NpuGflops : null)}" +
                (summary.NpuVerified == true ? $" · {summary.NpuProvider}" : "") + "\n\n" +
                "Même convolution · médiane de 3 essais\n" +
                (metrics.Calibration.Length == 0 ? "Étalonnage indisponible." :
                    string.Join("\n", metrics.Calibration.Select(Describe)));
            _copy.Text = "Copier le résultat";
            _copy.IsVisible = true;
        }
        catch (OperationCanceledException) { _result.Text = "Test interrompu. Gardez cette page ouverte et réessayez."; }
        catch (Exception ex)
        {
            _result.Text = $"Échec du test local · {ex.GetType().Name}. Aucun calcul partagé.";
            _copy.IsVisible = true;
        }
        finally
        {
            _active = null;
            _start.IsEnabled = _open.IsEnabled = true;
        }
    }

    // Exercise the managed binding and the native create/dispose pair only. No SDP, ICE gathering,
    // account session, peer address or work offer is involved in this isolated test.
    private static string CheckTransport()
    {
        const string prefix = "\nWebRTC ARM64 · ";
        try
        {
            if (!PhoneDirect.Available) return prefix + "bibliothèque indisponible";
            using var phone = new RegionAnswer();
            return prefix + "initialisation locale réussie, transfert non testé";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return prefix + "échec de l’initialisation locale";
        }
    }

    private static string Rate(double? rate) => rate is > 0 && double.IsFinite(rate.Value)
        ? rate.Value.ToString("0.###") : "non mesuré";

    // Include per-backend evidence only in the report explicitly copied by the tester.
    private static string DescribeChains(RegionMeasurement[] probes)
    {
        const string header = "\nMatMul [24×16, 16×32] + biais [32] + ReLU · FP32";
        if (probes.Length == 0) return header + " · non mesuré";
        return header + "\n" + string.Join("\n", probes.Select(sample =>
        {
            string target = $"{sample.Target.Processor} · {sample.Target.Provider} #{sample.Target.Index}";
            if (!sample.Supported) return $"{target} · non vérifié ({sample.Status})";
            return $"{target} · 4 résultats exacts · compilation {sample.Compilation.TotalMilliseconds:F3} ms · " +
                $"premier calcul {sample.FirstRun.TotalMilliseconds:F3} ms · médiane {sample.Run.TotalMilliseconds:F3} ms " +
                $"avec transferts · entrée {sample.InputBytes} o, sortie {sample.OutputBytes} o";
        }));
    }

    private static string Describe(PhoneMeasurement row)
    {
        string kind = row.Kind == "Accelerator" ? "Accélérateur, NPU non confirmé" : row.Kind;
        string outcome = row.Verified ? $"{row.MedianMs:F2} ms" : "non vérifié";
        string choice = row.Selected ? " · sélection locale" : "";
        return $"{kind} · {row.Provider} · {row.Device} · {outcome}{choice}";
    }
}
