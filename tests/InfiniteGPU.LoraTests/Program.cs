using InfiniteGPU.LoraTests;
using InfiniteGPU.Node;
using Microsoft.Extensions.Configuration;

using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
Console.CancelKeyPress += (_, cancel) => { cancel.Cancel = true; limit.Cancel(); };
if (args.Length == 0)
{
    await TrainingTests.RunAsync(limit.Token);
    return 0;
}
var config = new ConfigurationBuilder().AddCommandLine(args[1..]).Build();
if (args[0] == "join")
{
    var options = LanguageBenchmark.Settings(1);
    config.GetRequiredSection("Compute").Bind(options);
    options.Validate();
    return await WorkerHost.JoinAsync(config, options, limit.Token);
}
if (args[0] != "bench") throw new ArgumentException("Expected no arguments or bench --model <folder> --cache <folder>.");
await LanguageBenchmark.RunAsync(config, limit.Token);
return 0;
