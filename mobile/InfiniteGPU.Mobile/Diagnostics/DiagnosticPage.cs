using Microsoft.Maui.Controls.Shapes;

namespace InfiniteGPU.Mobile.Diagnostics;

internal sealed class DiagnosticPage : ContentPage
{
    private static readonly Color Ink = Color.FromArgb("#12284B");
    private static readonly Color Blue = Color.FromArgb("#124BBB");
    private readonly Button run = new()
    {
        Text = "Tester ce téléphone", FontSize = 17, FontAttributes = FontAttributes.Bold,
        BackgroundColor = Blue, TextColor = Colors.White, MinimumHeightRequest = 54, CornerRadius = 14
    };
    private readonly Label report = new() { TextColor = Ink, FontSize = 15, LineHeight = 1.28 };
    private readonly Button copy = new()
    {
        Text = "Copier le rapport", TextColor = Blue, BackgroundColor = Colors.White, CornerRadius = 14,
        MinimumHeightRequest = 50
    };
    private readonly ActivityIndicator progress = new() { Color = Blue, IsVisible = false };

    public DiagnosticPage()
    {
        SafeAreaEdges = SafeAreaEdges.All;
        BackgroundColor = Color.FromArgb("#F3F7FF");
        var results = new VerticalStackLayout
        {
            IsVisible = false, Spacing = 12,
            Children =
            {
                new Border
                {
                    StrokeShape = new RoundRectangle { CornerRadius = 16 }, StrokeThickness = 0,
                    BackgroundColor = Colors.White, Padding = 18, Content = report
                },
                copy
            }
        };
        var title = new Label
        {
            Text = "Quelles puces peuvent calculer sur ce téléphone ?", FontSize = 28,
            FontAttributes = FontAttributes.Bold, TextColor = Ink
        };
        SemanticProperties.SetHeadingLevel(title, SemanticHeadingLevel.Level1);
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 18, Padding = new Thickness(22, 32, 22, 28), MaximumWidthRequest = 600,
                Children =
                {
                    new HorizontalStackLayout
                    {
                        Spacing = 10, Children =
                        {
                            new Image { Source = "brandmark.png", WidthRequest = 48, HeightRequest = 32 },
                            new Label { Text = "InfiniteGPU", FontSize = 20, FontAttributes = FontAttributes.Bold,
                                TextColor = Blue, VerticalOptions = LayoutOptions.Center }
                        }
                    },
                    title,
                    new Label
                    {
                        Text = "Testez le même calcul sur le CPU, le GPU avec Vulkan et les pilotes NNAPI. Sur l’Exynos 2200, vérifiez aussi si Android expose la bibliothèque Samsung. Le test reste sur le téléphone et ne consomme aucun crédit.",
                        FontSize = 16, LineHeight = 1.28, TextColor = Color.FromArgb("#405470")
                    },
                    run, progress, results
                }
            }
        };
        run.Clicked += async (_, _) =>
        {
            run.IsEnabled = false;
            progress.IsVisible = progress.IsRunning = true;
            results.IsVisible = false;
            try { report.Text = await Task.Run(HardwareProbe.Run); }
            catch (Exception error) { report.Text = $"Test interrompu · {error.GetBaseException().GetType().Name}"; }
            finally
            {
                run.Text = "Relancer le test";
                copy.Text = "Copier le rapport";
                progress.IsVisible = progress.IsRunning = false;
                results.IsVisible = run.IsEnabled = true;
            }
        };
        copy.Clicked += async (_, _) =>
        {
            try
            {
                await Clipboard.Default.SetTextAsync(report.Text);
                copy.Text = "Rapport copié";
            }
            catch (Exception) { copy.Text = "Copie impossible · Réessayer"; }
        };
    }
}
