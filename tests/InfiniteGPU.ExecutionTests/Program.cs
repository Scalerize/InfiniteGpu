using InfiniteGPU.DispatchTests;
using InfiniteGPU.ExecutionTests;

if (args is ["--placement-bench"]) { PlacementBenchmarks.Run(); return; }
PlacementScenarios.Verify();
DepthPlacementScenarios.Verify();
RelayPlacementScenarios.Verify();
PromptRouteScenarios.Verify();
if (args is ["--placement"]) return;
if (args is ["--catalog"]) { await BrokerScenarios.CatalogAsync(); return; }
var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("TestHost/appsettings.json", optional: false).Build();

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
await using var database = new TestDatabase(settings, timeout.Token);
await database.CreateAsync();
if (args is [] or ["--prompt-route"]) await PromptRouteScenarios.RunAsync(database);
if (args is ["--prompt-route"]) return;
if (args is ["--acquisition"]) { await AcquisitionScenarios.RunAsync(database); return; }
if (args is ["--availability"]) { await AvailabilityScenarios.RunAsync(database); return; }
if (args is ["--broker"]) { await new BrokerScenarios(database).RunAsync(); return; }
if (args is ["--training-quotes"]) { await new BrokerScenarios(database).TrainingQuotesAsync(); return; }
if (args is ["--admission"]) { await new BrokerScenarios(database).AdmissionLoadAsync(); return; }
if (args is ["--completions"]) { await new BrokerScenarios(database).RunCompletionsAsync(); return; }
if (args is ["--inference"]) { await InferenceScenarios.RunAsync(database); return; }
await HistoryScenarios.RunAsync(database);
if (args is ["--history"]) return;
await SubmissionScenarios.RunAsync(database);
if (args is ["--submission"]) return;
var suite = new PlanScenarios(database);
await suite.RunAsync();
if (args is ["--azurite", var script]) await ArtifactScenarios.RunAsync(database, script);
await InferenceScenarios.RunAsync(database);
Console.WriteLine("All execution scenarios passed.");
