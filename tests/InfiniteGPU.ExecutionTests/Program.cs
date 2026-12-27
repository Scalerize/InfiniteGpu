using InfiniteGPU.DispatchTests;
using InfiniteGPU.ExecutionTests;

if (args is ["--placement-bench"]) { PlacementBenchmarks.Run(); return; }
if (args is ["--batch-contracts"]) { AutomaticBatchContracts.Verify(); return; }
if (args is ["--tensor-fit"]) { TensorPlacementScenarios.Feasibility(); return; }
if (args is ["--tensor-fleet"]) { TensorPlacementScenarios.Fleet(); return; }
if (args is ["--tensor-training"]) { TensorPlacementScenarios.CheckTensorTraining(); return; }
if (args is ["--tensor-fit", var seed, var trials])
{
    TensorPlacementScenarios.Feasibility(int.Parse(seed), int.Parse(trials));
    return;
}
TensorPlacementScenarios.Verify();
TensorSectionScenarios.Verify();
FilterStreamingScenarios.Verify();
if (args is ["--tensor"]) return;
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
if (args is ["--decoder-route", var repository, var revision])
{
    await DecoderRouteScenarios.CheckAsync(database, repository, revision);
    return;
}
if (args is ["--prompt-route"]) { await PromptRouteScenarios.RunAsync(database); return; }
if (args is ["--acquisition"]) { await AcquisitionScenarios.RunAsync(database); return; }
if (args is ["--availability"]) { await AvailabilityScenarios.RunAsync(database); return; }
if (args is ["--broker"]) { await new BrokerScenarios(database).RunAsync(); return; }
if (args is ["--tensor-sql"]) { await new BrokerScenarios(database).TensorBrokerAsync(); return; }
if (args is ["--tensor-training-sql"]) { await new BrokerScenarios(database).TensorTrainingOffersAsync(); return; }
if (args is ["--tensor-api"]) { await new BrokerScenarios(database).TensorCompletionAsync(); return; }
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
// Prompt routing persists pending jobs. Run it after checks of the initial fleet totals.
if (args is []) await PromptRouteScenarios.RunAsync(database);
Console.WriteLine("All execution scenarios passed.");
