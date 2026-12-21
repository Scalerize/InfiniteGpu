using InfiniteGPU.DispatchTests;

var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("TestHost/appsettings.json", optional: false).Build();

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
await using var database = new TestDatabase(settings, timeout.Token);
await database.CreateAsync();
var scenarios = new DispatchScenarios(database);
if (args is ["--stripe-mode"])
{
    await scenarios.RunStripeModeAsync();
    return;
}
if (args is ["--compatibility"])
{
    await scenarios.RunCompatibilityAsync();
    return;
}
if (args is ["--ingress"])
{
    await scenarios.RunIngressAsync();
    return;
}
if (args is ["--finance"])
{
    await scenarios.RunFinanceAsync();
    return;
}
if (args is ["--host"])
{
    await scenarios.RunHostAsync();
    return;
}
await scenarios.RunAsync();
Console.WriteLine("All dispatch scenarios passed.");
