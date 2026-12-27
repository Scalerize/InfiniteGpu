using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record CatalogForm(string Path, JsonObject Body, string CreatePath, JsonObject CreateBody)
    {
        private static string Route(RunTarget target) => target switch
        {
            RunTarget.Network => "/api/model-runs",
            RunTarget.Personal => "/api/personal/model-runs",
            RunTarget.Mixed => "/api/mixed/model-runs",
            _ => throw new InvalidDataException("Unknown execution destination.")
        };

        internal RunTarget Target => Enum.GetValues<RunTarget>().Single(target => Route(target) == CreatePath);
        internal string UploadPath => Route(Target).Replace("/model-runs", "/tasks/upload-url", StringComparison.Ordinal);
        internal bool For(ModelSignature model) =>
            Body["definition"]?["model"]?.GetValue<string>() == model.Model &&
            Body["definition"]?["pipeline"]?.GetValue<string>() == model.Pipeline;

        internal static async Task<CatalogForm[]> ReadAsync(string? file, CancellationToken ct)
        {
            if (file == null) return [];
            await using var stream = File.OpenRead(file);
            Require(stream.Length is > 0 and <= 1048576);
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, ct);
            await VerifyEvidenceAsync(file, bytes, ct);
            var forms = Present(JsonSerializer.Deserialize<CatalogForm[]>(bytes, JsonSerializerOptions.Web));
            Require(forms.Length > 0 && forms.DistinctBy(form => form.Body["taskId"]?.GetValue<string>()).Count() == forms.Length);
            foreach (var form in forms)
            {
                // Never send a replay body to a host or path supplied by a capture.
                Require(form.CreatePath == Route(form.Target) && form.Path == form.CreatePath + "/quote");
                var accepted = form.CreateBody.DeepClone().AsObject();
                var run = Present(accepted["run"]).AsObject();
                Require(run.Remove("quoteId") && run.Remove("max_cost_usd") && JsonNode.DeepEquals(form.Body, accepted));
            }
            return forms;
        }

        private static async Task VerifyEvidenceAsync(string file, byte[] bytes, CancellationToken ct)
        {
            const string suffix = "-request.json";
            string name = System.IO.Path.GetFileName(file);
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return;
            string report = file[..^suffix.Length] + "-report.json";
            if (!File.Exists(report)) return;
            await using var stream = File.OpenRead(report);
            Require(stream.Length is > 0 and <= 1048576);
            using var evidence = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var hashes = evidence.RootElement.GetProperty("sha256");
            Require(hashes.GetProperty(name).GetString() == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                hashes.GetProperty("input.png").GetString() == FileScenarios.CatalogImageDigest());
        }

        internal static CatalogForm Create(ModelSignature signature, RunTarget target)
        {
            var id = Guid.NewGuid();
            var inputs = VideoInputs(signature);
            if (signature.Inputs.Any(f => f.Kind == "image"))
                inputs["image"] = JsonSerializer.SerializeToElement(ArtifactReference.Create(id, Guid.NewGuid(),
                    TaskUploadFileType.Input, "image", "png"));
            var run = new ManualModelRun(Definition(signature), new ModelRun(inputs), TaskId: id);
            var body = Present(JsonSerializer.SerializeToNode(run, JsonSerializerOptions.Web)).AsObject();
            string path = Route(target);
            return new(path + "/quote", body, path, body.DeepClone().AsObject());
        }

        internal static TemplateDefinition Definition(ModelSignature model) =>
            new(model.Source, model.Model, model.Inputs, model.Outputs, model.Revision, model.Pipeline)
                { ComponentPins = model.ComponentPins, Adapter = model.Adapter };

        internal static Dictionary<string, JsonElement> VideoInputs(ModelSignature model) =>
            model.Inputs.Where(f => f.Kind == "text").ToDictionary(f => f.Name,
                _ => JsonSerializer.SerializeToElement("Blue paper boat on a pond."), StringComparer.Ordinal);
    }

    private sealed partial class FileScenarios
    {
        private async Task RejectCatalogRunAsync(AppDbContext db, string model, string code)
        {
            var id = Guid.NewGuid();
            var request = new
            {
                taskId = id,
                definition = new TemplateDefinition("pipeline", model, [new("prompt", "text")],
                    [new("video", "binary", "mp4")], Pipeline: "text-to-video"),
                run = new { inputs = new { prompt = "Blue paper boat on a pond." } }
            };
            foreach (var route in new[] { "/api/model-runs/quote", "/api/model-runs" })
            {
                var error = await PostAsync(_owner, route, 422, request);
                Require(error.GetProperty("code").GetString() == code);
            }
            Require(await TaskAccounts.Submission(db, Requester, id, ct) is { ExistingDigest: null });
        }

        private async Task<QuoteDto> CatalogQuoteAsync(string bearer, string route, object body)
        {
            var response = await PostAsync(bearer, route, 200, body);
            var quote = Present(response.Deserialize<QuoteDto>(JsonSerializerOptions.Web));
            Require(quote is { Currency: "USD", Unit: "item", Units: 1, OutputUnits: 0,
                TransfersBilled: false, QuoteId.Length: 48, Profile: "cpu" or "memory" });
            return quote;
        }

        private async Task SubmitCatalogFormAsync(AppDbContext db, ModelSignature signature, CatalogForm form)
        {
            var (id, quote) = await CreateCatalogFormAsync(signature, form);
            await CheckCatalogPlanAsync(db, id, signature, quote, form.Target, null);
        }

        private async Task<(Guid Id, QuoteDto Quote)> CreateCatalogFormAsync(ModelSignature signature, CatalogForm form)
        {
            string path = form.CreatePath;
            var id = Guid.Parse(Present(form.Body["taskId"]).GetValue<string>());
            Require(id != Guid.Empty && Guid.Parse(Present(form.CreateBody["taskId"]).GetValue<string>()) == id &&
                form.For(signature) && form.Body["definition"]?["revision"]?.GetValue<string>() == signature.Revision);
            if (signature.Inputs.Any(f => f.Kind == "image"))
            {
                string pathToImage = Present(form.Body["run"]?["inputs"]?["image"]).GetValue<string>();
                Require(ArtifactReference.TryParse(pathToImage, out var file) && file.TaskId == id &&
                    file is { FileType: TaskUploadFileType.Input, InputName: "image", FileExtension: "png" });
                if (port > 0)
                {
                    var slot = await PostAsync(_owner, form.UploadPath, 200, file);
                    Require(slot.GetProperty("blobUri").GetString() == pathToImage);
                    await PutAsync(slot.GetProperty("uploadUri").GetString(), Image);
                }
            }
            var quote = await CatalogQuoteAsync(_owner, form.Path, form.Body);
            // Replace only the UI simulator's quote and ceiling with the local API's decision.
            var order = form.CreateBody.DeepClone().AsObject();
            var run = Present(order["run"]).AsObject();
            run["quoteId"] = quote.QuoteId;
            run["max_cost_usd"] = decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture);
            var created = await PostAsync(_owner, path, 202, order);
            Require(created.GetProperty("taskId").GetGuid() == id);
            var replay = await PostAsync(_owner, path, 202, order);
            Require(replay.GetProperty("taskId").GetGuid() == id);
            return (id, quote);
        }

        private async Task SubmitCatalogApiAsync(AppDbContext db, ModelSignature signature)
        {
            var definition = CatalogForm.Definition(signature) with { Source = "huggingface" };
            var inputs = CatalogForm.VideoInputs(signature);
            Guid? uploadGroup = null;
            if (signature.Inputs.Any(f => f.Kind == "image"))
            {
                var upload = await PostAsync(_general, "/v1/uploads", 200,
                    new { files = new[] { new { field = "image", extension = "png" } } });
                uploadGroup = upload.GetProperty("uploadGroup").GetGuid();
                var uploadId = await PutAsync(upload.GetProperty("files")[0], Image);
                inputs["image"] = JsonSerializer.SerializeToElement(new { uploadId });
            }
            var run = new ModelRun(inputs);
            var quote = await CatalogQuoteAsync(_general, "/v1/quotes", new { definition, run, uploadGroup });
            var order = new
            {
                source = definition.Source, type = "Inference", definition, uploadGroup,
                run = run with { QuoteId = quote.QuoteId, MaxCostUsd = decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture) }
            };
            var replayKey = Guid.NewGuid().ToString("N");
            var created = await PostAsync(_general, "/v1/tasks/create", 201, order, replayKey);
            var id = created.GetProperty("id").GetGuid();
            Require(id != Guid.Empty && created.GetProperty("viaApi").GetBoolean() && created.GetProperty("synthetic").GetBoolean());
            var replay = await PostAsync(_general, "/v1/tasks/create", 201, order, replayKey);
            Require(replay.GetProperty("id").GetGuid() == id);
            await CheckCatalogPlanAsync(db, id, signature, quote, RunTarget.Network, _generalId);
        }
    }
}
