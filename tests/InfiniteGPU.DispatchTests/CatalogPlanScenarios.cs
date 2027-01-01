using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.OnnxClusterTests;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // No worker process connects. Placement simulates the first SQL reservation only.
    internal async Task CatalogPlansAsync(string directory, string? azurite, string? webview, int placementWorkers = 0)
    {
        bool placement = placementWorkers > 0;
        var records = Path.Combine(directory, "api-expected.jsonl");
        if (!File.Exists(records)) records = Path.Combine(directory, "inspect.jsonl");
        var cases = (await File.ReadAllLinesAsync(records, _ct))
            .Select(line => Present(JsonSerializer.Deserialize<CatalogCase>(line))).ToArray();
        Require(cases.Length > 0 && cases.DistinctBy(item => item.Repository).Count() == cases.Length);
        await SeedAsync();
        await using var db = database.Open();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct);
        using var router = new ReplayHub();
        await using var storage = azurite == null ? null : await LocalStorage.StartAsync(azurite, _ct);
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            // The test drives the normal refit and reservation services synchronously. Do not
            // let the background loop deliver a lease to a simulated connection.
            if (placement)
                services.Remove(services.Single(s => !s.IsKeyedService && s.ImplementationType == typeof(DispatchWorker)));
            services.RemoveAll<HubClient>();
            services.AddSingleton(_ => new HubClient(router));
            if (storage == null)
            {
                services.RemoveAll<IModelUploads>();
                services.AddSingleton<IModelUploads>(new CatalogImages());
            }
            else
            {
                services.RemoveAll<BlobServiceClient>();
                services.AddSingleton(storage.CreateClient());
            }
        });
        try
        {
            using var http = HostClient(app);
            await using var unused = Socket(app, Provider, "catalog-plans");
            var client = new FileScenarios(http, storage?.Port ?? 0, app, unused, database.Sql, _ct);
            string metadata = Path.Combine(directory, "metadata");
            if (placement)
                await client.VerifyCatalogPlacementAsync(cases, metadata, router, db, Present(webview), placementWorkers);
            else
                await client.VerifyCatalogAsync(cases, metadata, router, db, webview);
        }
        finally { await app.StopAsync(_ct); }
    }

    // Without Azurite only the image measurement is substituted. The normal binder
    // still validates the task-scoped artifact reference and applies the input limits.
    private sealed class CatalogImages : IModelUploads
    {
        internal static InputMeasurement Pixel { get; } = FileScenarios.MeasureCatalogImage();
        public Task<InputMeasurement> MeasureAsync(ArtifactAddress address, string owner, int headerBytes,
            CancellationToken ct)
        {
            Require(owner == Requester && address is { FileType: TaskUploadFileType.Input,
                InputName: "image", FileExtension: "png" } && headerBytes > 0);
            return Task.FromResult(Pixel);
        }

        public Task<Source?> FindModelAsync(Guid key, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<FileRow> FindFiles(Guid key, Guid source, int version, Guid[] ids, Guid? exchangeRoot) => throw new NotSupportedException();
        public Task<UploadTicket> StageAsync(string owner, Guid key, ArtifactAddress address, int version, CancellationToken ct)
            => throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed partial class FileScenarios
    {
        internal static InputMeasurement MeasureCatalogImage() => new(Image.Length, ImageHeader.Read(Image));
        internal static string CatalogImageDigest() => Digest(Image);

        internal async Task VerifyCatalogAsync(CatalogCase[] cases, string metadata, ReplayHub router,
            AppDbContext db, string? webview)
        {
            var ui = await CatalogForm.ReadAsync(webview, ct);
            var key = await PostAsync(_owner, "/api/keys", 201,
                new { name = "Offline catalog", templatesOnly = false, synthetic = true });
            _general = Present(key.GetProperty("secret").GetString());
            _generalId = key.GetProperty("id").GetGuid();
            var apiShapes = new HashSet<(string Task, bool Variant, bool Adapter, bool Components)>();
            int inspected = 0, blocked = 0, operations = 0, forms = 0, desktop = 0;
            var balance = await TestQueries.Balance(db, Requester, ct);
            foreach (var item in cases)
            {
                using var upstream = new HubSurvey.Audit(metadata, true, item.Repository);
                using var transport = new HttpMessageInvoker(upstream, false);
                router.Current = transport;
                Console.WriteLine($"CATALOG {item.Repository}");
                var signature = await SelectCatalogModelAsync(item, db);
                Require(upstream.Blocker == null);
                if (signature == null) { blocked++; continue; }
                inspected++;
                long bytes = upstream.Bytes;
                int requests = upstream.Requests;
                foreach (string task in item.Tasks)
                {
                    var selected = await SelectVideoOperationAsync(item, signature, task);
                    bool image = selected.Inputs.Any(f => f.Kind == "image");
                    Require(task == (image ? "image-to-video" : "text-to-video"));
                    foreach (var target in new[] { RunTarget.Network, RunTarget.Personal, RunTarget.Mixed })
                    {
                        await SubmitCatalogFormAsync(db, selected, CatalogForm.Create(selected, target));
                        desktop++;
                    }
                    foreach (var form in ui.Where(form => form.For(selected)))
                    {
                        await SubmitCatalogFormAsync(db, selected, form);
                        forms++;
                    }
                    if ((!image || port > 0) && apiShapes.Add((task, item.Variant != null,
                        selected.Adapter != null, selected.ComponentPins is { Count: > 0 })))
                        await SubmitCatalogApiAsync(db, selected);
                    Require(upstream.Requests == requests && upstream.Bytes == bytes && upstream.Blocker == null);
                    operations++;
                }
                router.Current = null;
            }
            Require(inspected > 0 && inspected + blocked == cases.Length && desktop == operations * 3 &&
                operations == cases.Sum(item => item.Tasks.Length) && forms == ui.Length &&
                await TestQueries.Balance(db, Requester, ct) == balance);
            Console.WriteLine($"PASS offline catalog {inspected} signatures, {blocked} refusals, {operations} operations, " +
                $"{desktop} desktop + {apiShapes.Count} API key + {forms} WebView quotes, creations and cancellations, " +
                $"image={(port == 0 ? "in-memory" : "Azurite")}, no leases or charges.");
        }

        private async Task<ModelSignature> SelectVideoOperationAsync(CatalogCase item, ModelSignature signature, string task)
        {
            var selection = new { model = signature.Model, revision = signature.Revision, pipeline = task,
                componentPins = signature.ComponentPins, adapter = signature.Adapter };
            var selected = Present((await PostAsync(_owner, "/api/models/inspect", 200, selection))
                .Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(selected.Pipeline == task && selected.Model == signature.Model &&
                selected.Revision == signature.Revision && selected.ModelBytes == item.ModelBytes);
            item.CheckExecution(task, selected.Source, selected.Runtime);
            ComponentSelection.Check(signature.ComponentPins, selected.ComponentPins ?? new Dictionary<string, string>(),
                signature.Adapter, selected.Adapter);
            Require(selected.Outputs is [{ Name: "video", Kind: "binary", Format: "mp4" }]);
            return selected;
        }

        private async Task<ModelSignature?> SelectCatalogModelAsync(CatalogCase item, AppDbContext db)
        {
            const string inspect = "/api/models/inspect";
            string model = item.Variant ?? item.Repository;
            IReadOnlyDictionary<string, string>? pins = item.Selection?.Components;
            if (item.Variant != null || item.Selection != null)
            {
                var menu = await PostAsync(_owner, inspect, 422, new { model = item.Repository });
                if (item.Variant != null)
                    Require(menu.GetProperty("alternatives").GetProperty("variants").EnumerateArray()
                        .Any(v => v.GetString() == item.Variant));
                if (item.Selection?.Adapter is { } adapter)
                    Require(menu.GetProperty("alternatives").GetProperty("adapterFiles").EnumerateArray()
                        .Any(v => v.GetString() == adapter.File));
                if (pins is { Count: > 0 })
                {
                    if (item.Variant != null || item.Selection?.Adapter != null)
                        menu = await PostAsync(_owner, inspect, 422,
                            new { model, revision = item.Revision, adapter = item.Selection?.Adapter });
                    pins = InteractivePins(menu, pins);
                }
            }
            bool success = item.Outcome == "inspected";
            var response = await PostAsync(_owner, inspect, success ? 200 : 422, new
            {
                model, revision = item.Variant == null && item.Selection == null ? null : item.Revision,
                componentPins = pins, adapter = item.Selection?.Adapter
            });
            if (!success)
            {
                Require(item.Tasks.Length == 0 && item.Reason != null);
                var code = JsonNamingPolicy.SnakeCaseLower.ConvertName(Present(item.Reason));
                Require(response.GetProperty("code").GetString() == code);
                await RejectCatalogRunAsync(db, model, code);
                Console.WriteLine($"  REFUSED inspection, quote and creation HTTP 422 ({code})");
                return null;
            }
            var signature = Present(response.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(signature.Model == model && signature.Revision == item.Revision &&
                signature.ModelBytes == item.ModelBytes && item.Tasks.Length > 0);
            item.CheckExecution(signature.Pipeline, signature.Source, signature.Runtime);
            if (item.Tasks.Length > 1)
                Require(signature.Operations != null && item.Tasks.ToHashSet().SetEquals(signature.Operations.Select(x => x.Pipeline)));
            ComponentSelection.Check(item.ComponentPins, signature.ComponentPins ?? new Dictionary<string, string>(),
                item.Selection?.Adapter, signature.Adapter);
            return signature;
        }
    }
}
