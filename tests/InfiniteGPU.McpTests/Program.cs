using InfiniteGPU.McpTests;

if (args is not ([] or ["--sql"]))
{
    Console.Error.WriteLine("Usage: InfiniteGPU.McpTests [--sql]");
    return 2;
}
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
await Matrix.CheckAsync();
await Scenarios.HttpAsync(timeout.Token);
if (args is ["--sql"]) await Scenarios.SqlAsync(timeout.Token);
return 0;
