using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Training;
using InfiniteGPU.Training.Application;
using InfiniteGPU.Training.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// Stdout belongs exclusively to the binary wire. Library Console.WriteLine calls go to stderr.
Console.SetOut(Console.Error);
if (args is not ["--pipe"]) return 2;
if (OperatingSystem.IsWindows())
{
    AppContainerToken.RequireCurrent();
    _ = WindowsWorkerJob.ReadCurrentLimit();
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    DisableDefaults = true,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Configuration.SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
    .AddEnvironmentVariables("INFINITEGPU_");
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging")).AddJsonConsole();
builder.Services.AddOptions<TrainingWorkerOptions>()
    .Bind(builder.Configuration.GetRequiredSection("Training"))
    .Validate(o => o.IntraOpThreads is >= 1 and <= 256, "Training:IntraOpThreads")
    .Validate(o => o.MaxTensors is >= 2 and <= 4096, "Training:MaxTensors")
    .Validate(o => o.MaxBatchBytes > 0 && o.MaxBatchBytes <= Array.MaxLength, "Training:MaxBatchBytes")
    .Validate(o => o.MaxJobMinutes is >= 1 and <= 10_080, "Training:MaxJobMinutes")
    .Validate(o => o.MaxMessageCharacters is >= 1024 and <= 4_194_304, "Training:MaxMessageCharacters")
    .ValidateOnStart();
builder.Services.AddSingleton<ITrainingEngine, OrtTrainingEngine>();
builder.Services.AddSingleton<TrainingWorker>();

using var host = builder.Build();
try
{
    await host.StartAsync();
    var worker = host.Services.GetRequiredService<TrainingWorker>();
    var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
    return await worker.ExecuteAsync(lifetime.ApplicationStopping);
}
catch (OptionsValidationException)
{
    return 2;
}
finally
{
    await host.StopAsync();
}
