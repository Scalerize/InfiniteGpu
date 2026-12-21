using InfiniteGPU.Pair;
using Microsoft.Extensions.Configuration;

var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json")
    .Build().GetRequiredSection("Pair").Get<PairSettings>() ?? throw new InvalidDataException("Pair settings missing.");
using var interrupted = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; interrupted.Cancel(); };
bool interactive = args.Length == 0;
try
{
    var status = await PairExperiment.RunAsync(args, settings, interrupted.Token);
    Console.WriteLine("Test termine. Vous pouvez fermer cette fenetre.");
    return status;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Essai interrompu ou delai depasse.");
    return 130;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Impossible de terminer le test ({error.GetType().Name}).");
    if (error is HttpRequestException)
        Console.Error.WriteLine("Verifiez l'acces HTTPS a Hugging Face et l'espace disponible.");
    if (error is HttpRequestException { StatusCode: { } httpStatus })
        Console.Error.WriteLine($"Code HTTP : {(int)httpStatus}. Les tenseurs deja enregistres seront reutilises.");
    if (error is InvalidDataException)
        Console.Error.WriteLine("Verifiez la revision du programme, la date et les fichiers de connexion de cette session.");
    if (error is IOException or TimeoutException)
        Console.Error.WriteLine("Verifiez les fichiers de connexion. Certains reseaux bloquent les connexions UDP directes.");
    if (error is System.ComponentModel.Win32Exception win)
        Console.Error.WriteLine($"Impossible d'appliquer le plafond de memoire Windows (code {win.NativeErrorCode}).");
    if (args.Contains("--local") && error.StackTrace != null) Console.Error.WriteLine(error.StackTrace);
    return 1;
}
finally
{
    if (interactive && !Console.IsInputRedirected)
    {
        Console.WriteLine("Appuyez sur Entree pour quitter.");
        Console.ReadLine();
    }
}
