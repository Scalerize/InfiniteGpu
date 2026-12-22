#if DISPATCH_REAL_PIPELINES
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.OnnxClusterTests;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Windows only. Supply -p:EnableRealPipelines=true at build time. The ordinary suite neither
    // stages Python nor loads model data. All checkpoints are local and pinned to reviewed revisions.
    private sealed record Checkpoint(string Name, string Repository, string Revision, string Pipeline, bool Template)
    {
        internal (PipelineBundle Bundle, DirectoryInfo Directory) Read(string root)
        {
            var directory = new DirectoryInfo(Path.Combine(root, Repository.Replace('/', '_'), Revision));
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Missing local checkpoint {Repository}@{Revision}.");
            var files = new List<PipelineFile>();
            foreach (var file in directory.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    file.Extension is not (".json" or ".txt" or ".jinja" or ".model" or ".safetensors") ||
                    file.Length > (file.Extension == ".safetensors" ? 2 * GiB : 32L << 20))
                    throw new InvalidDataException("Unexpected file in a local model.");
                files.Add(new PipelineFile(file.Name, file.Name, file.Length, null));
            }
            Require(files.Any(f => f.Name == "model.safetensors") && files.Any(f => f.Name == "config.json"));
            using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.FullName, "config.json")));
            var architecture = Present(config.RootElement.GetProperty("model_type").GetString());
            Require(PipelineCatalog.Supports(Pipeline, architecture));
            var bundle = new PipelineBundle(Repository, Revision, Pipeline, architecture, "offline-test", files);
            Require(bundle.Bytes is > 0 and <= 2 * GiB);
            return (bundle, directory);
        }
    }

    private static readonly Checkpoint[] RealModels =
    [
        new("minilm", "sentence-transformers/all-MiniLM-L6-v2", "1110a243fdf4706b3f48f1d95db1a4f5529b4d41", "sentence-similarity", false),
        new("vits", "kakao-enterprise/vits-ljs", "3bcb8321394f671bd948ebf0d086d694dda95464", "text-to-audio", true),
        new("whisper", "openai/whisper-tiny", "169d4a4341b33bc18d8881c4b69c2e104e1cc0af", "automatic-speech-recognition", true),
        new("smolvlm", "HuggingFaceTB/SmolVLM-256M-Instruct", "d039ab0d4b9311b617e8ffec1d06c8464364aeb3", "image-text-to-text", false),
        new("blip", "Salesforce/blip-vqa-base", "787b3d35d57e49572baabd22884b3d5a05acf072", "visual-question-answering", false),
        new("vilt", "SergioAnaut/vilt-finetuned-fashion-vqa-1000", "f4306494e02a25e164e9694ed954881b977b7ad7", "visual-question-answering", true),
        new("layoutlm", "impira/layoutlm-document-qa", "beed3c4d02d86017ebca5bd0fdf210046b907aa6", "document-question-answering", false),
        new("clap", "laion/clap-htsat-fused", "365dea6ef167def6676140ed93bbc43f84dabb28", "zero-shot-audio-classification", true),
        new("parakeet", "FastFlowLM/Parakeet-TDT-0.6B-v2-NPU2", "222a14eb7705e76b3a3dddd060f1f190507e2c6a", "automatic-speech-recognition", false)
    ];

    [SupportedOSPlatform("windows")]
    internal async Task RealPipelinesAsync(string[] args)
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "desktop", "InfiniteGPU.Pipelines", "worker.py")))
            repo = repo.Parent ?? throw new DirectoryNotFoundException("Run the test from a repository build.");
        string script = Path.Combine(repo.FullName, "artifacts", "api-test-azurite", "node_modules", "azurite",
            "dist", "src", "blob", "main.js");
        if (args.Length != 0 && args[0].EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            script = args[0];
            args = args[1..];
        }
        var selected = args.ToHashSet(StringComparer.Ordinal);
        if (selected.Except(RealModels.Select(m => m.Name)).Any())
            throw new ArgumentException("Expected --pipelines-real [azurite/main.js] " +
                string.Join(' ', RealModels.Select(m => $"[{m.Name}]")));
        if (selected.Contains("whisper") || selected.Contains("parakeet")) selected.Add("vits");
        var models = Path.Combine(repo.FullName, "artifacts", "hf", "models");
        var package = Path.Combine(AppContext.BaseDirectory, "Pipelines", "InfiniteGPU.Pipelines.zip");
        await using (var stream = File.OpenRead(package))
        {
            string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, _ct));
            Require(digest == (await File.ReadAllTextAsync(package + ".sha256", _ct)).Trim().ToLowerInvariant());
        }
        Require(AppContainerWorker.PipelinesAvailable);
        await SeedAsync();
        await using var db = database.Open();
        Require(await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 5);
        await using var storage = await LocalStorage.StartAsync(script, _ct);
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            services.RemoveAll<BlobServiceClient>();
            services.AddSingleton(storage.CreateClient());
            services.AddScoped<ModelCatalogReader>();
            services.RemoveAll<IModelCatalogReader>();
            services.AddScoped<IModelCatalogReader, OfflineCatalog>();
        });
        try
        {
            using var http = HostClient(app);
            await using var worker = Socket(app, Provider, "real-pipelines");
            var api = new FileScenarios(http, storage.Port, app, worker, database.Sql, _ct);
            await api.ConnectAsync();
            byte[]? audio = null;
            foreach (var model in RealModels.Where(m => selected.Count == 0 || selected.Contains(m.Name)))
            {
                var (bundle, directory) = model.Read(models);
                Console.WriteLine($"Testing offline {model.Name} on {PipelineBundle.Runtime}.");
                var result = await api.RealModelAsync(model, bundle, directory, audio);
                if (model.Name == "vits") audio = result;
            }
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private sealed partial class FileScenarios
    {
        private sealed record OfflineResult(JsonElement Result, ExecutionMetricsDto Metrics, long PeakBytes, long LimitBytes);
        private sealed record OfflineOutput(string TensorName, string PayloadType,
            string? Payload = null, string? FileUrl = null, string? Format = null);

        [SupportedOSPlatform("windows")]
        internal async Task<byte[]?> RealModelAsync(Checkpoint model, PipelineBundle bundle,
            DirectoryInfo source, byte[]? audio)
        {
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(model.Repository, model.Revision, bundle);
            var lookup = new { model = model.Repository, revision = model.Revision, source = "pipeline" };
            var raw = await PostAsync(_general, "/v1/models/inspect", 200, lookup);
            var signature = Present(raw.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(signature.Pipeline == model.Pipeline && signature.Model == model.Repository &&
                signature.Revision == model.Revision && signature.Runtime == PipelineBundle.Runtime &&
                signature.ModelBytes == bundle.Bytes);
            var definition = new TemplateDefinition("pipeline", signature.Model, signature.Inputs, signature.Outputs,
                signature.Revision, signature.Pipeline, MaxNewTokens: 16);
            var template = model.Template ? await PublishAsync(model.Name, definition) : (Guid?)null;
            var route = template.HasValue ? $"/v1/templates/{template}" : "/v1";
            var key = model.Template ? _restricted : _general;
            var (inputs, field, media) = RealPipelineExamples.Example(model.Name, audio);
            Guid? uploadGroup = null;
            if (field != null)
            {
                var slot = new { field, extension = field == "image" ? "png" : "wav" };
                var upload = model.Template
                    ? await PostAsync(key, route + "/inputs", 200, slot)
                    : await PostAsync(key, "/v1/uploads", 200, new { files = new[] { slot } });
                if (!model.Template) uploadGroup = upload.GetProperty("uploadGroup").GetGuid();
                var uploadId = await PutAsync(model.Template ? upload : upload.GetProperty("files")[0], Present(media));
                inputs[field] = JsonSerializer.SerializeToElement(new { uploadId });
            }
            Require(signature.Inputs.All(f => f.Optional || inputs.ContainsKey(f.Name)));
            Require(inputs.Keys.All(name => signature.Inputs.Any(f => f.Name == name)));

            var run = new ModelRun(inputs, Version: template.HasValue ? 1 : null);
            object Body() => model.Template ? run : new { definition, run, uploadGroup };
            var quote = await PostAsync(key, route + "/quotes", 200, Body());
            var ceiling = Amount(quote, "maximumUsd");
            Require(ceiling > 0 && !quote.GetProperty("transfersBilled").GetBoolean());
            run = run with { QuoteId = quote.GetProperty("quoteId").GetString(), MaxCostUsd = ceiling };
            var ticket = await PostAsync(key, route + "/runs", 202, Body(), model.Name);
            var id = ticket.GetProperty("taskId").GetGuid();
            var work = await ReceiveAsync(id);
            var job = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Subtask.ParametersJson, JsonSerializerOptions.Web));
            Require(job.Pipeline.Model == model.Repository && job.Pipeline.Revision == model.Revision &&
                job.Pipeline.Pipeline == model.Pipeline && job.Pipeline.Runtime == PipelineBundle.Runtime &&
                job.Pipeline.ModelBytes == bundle.Bytes && job.Pipeline.Outputs.Length == 1);
            Require(inputs.Count == job.Inputs.Count);
            foreach (var (name, inline) in inputs)
                if (name != field) Require(JsonElement.DeepEquals(job.Inputs[name], inline));

            using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
            life.CancelAfter(TimeSpan.FromMinutes(6));
            var heartbeat = MaintainLeaseAsync(work, life.Token);
            OfflineResult response;
            try { response = await RunIsolatedAsync(job, work, source, bundle, media, life.Token); }
            finally
            {
                await life.CancelAsync();
                await heartbeat;
            }
            var output = job.Pipeline.Outputs.Single();
            var (published, bytes) = await PublishOutputAsync(work, output, response.Result);
            await worker.InvokeAsync("SubmitResult", new SubmitResultDto
            {
                SubtaskId = work.Subtask.Id, LeaseId = work.LeaseId, CompletedAtUtc = DateTimeOffset.UtcNow,
                Metrics = response.Metrics, Outputs = new[] { published }
            }, ct);
            var results = await ResultsAsync(key, id, 1);
            var value = results[0].GetProperty("outputs").GetProperty(output.Name);
            if (bytes != null)
            {
                var url = Local(value.GetProperty("url").GetString());
                var downloaded = await http.GetByteArrayAsync(url, ct);
                Require(downloaded.AsSpan().SequenceEqual(bytes));
                bytes = downloaded;
            }
            else
            {
                var expected = response.Result.GetProperty(output.Kind);
                Require(JsonElement.DeepEquals(expected, value));
                RealPipelineExamples.Verify(model.Name, value, response.Metrics, job.Pipeline.MaxNewTokens);
            }
            var replay = await PostAsync(key, route + "/runs", 202, Body(), model.Name);
            Require(replay.GetProperty("taskId").GetGuid() == id);
            var receipt = await GetAsync(key, $"/v1/runs/{id}/receipt");
            var charged = Amount(receipt, "chargedUsd");
            var paid = Amount(receipt, "providerUsd");
            Require(charged > 0 && charged <= ceiling && paid > 0 && charged == paid + Amount(receipt, "feeUsd"));
            Require(Amount(receipt, "reservedUsd") == 0 && Amount(receipt, "maximumUsd") == ceiling &&
                receipt.GetProperty("lines").GetArrayLength() == 1 && !receipt.GetProperty("transfersBilled").GetBoolean());
            bool tokens = model.Pipeline == "image-text-to-text";
            Require(receipt.GetProperty("unit").GetString() == (tokens ? "token" : "item"));
            Require(receipt.GetProperty("profile").GetString() == (tokens ? "decoder-cpu" : "cpu"));
            var line = receipt.GetProperty("lines")[0];
            Require(line.GetProperty("subtaskId").GetGuid() == work.Subtask.Id);
            Require(line.GetProperty("engine").GetString() == "cpu" && line.GetProperty("videoBytes").GetInt64() == 0);
            Require(line.GetProperty("inputUnits").GetInt32() == response.Metrics.InputUnits &&
                line.GetProperty("outputUnits").GetInt32() == response.Metrics.OutputUnits);
            Require(line.GetProperty("ramBytes").GetInt64() == response.Metrics.WorkingBytes);
            Require(Math.Abs(line.GetProperty("activeSeconds").GetDouble() - response.Metrics.ComputeSeconds) < .000001);
            Console.WriteLine(FormattableString.Invariant(
                $"PASS {model.Name} {(model.Template ? "template" : "direct")}, {output.Kind} output, active {response.Metrics.ComputeSeconds:F4}s, peak {response.PeakBytes >> 20}/{response.LimitBytes >> 20} MiB, charged {charged} USD, provider {paid} USD."));
            return bytes;
        }

        private static decimal Amount(JsonElement value, string name) =>
            decimal.Parse(Present(value.GetProperty(name).GetString()), CultureInfo.InvariantCulture);

        private async Task MaintainLeaseAsync(ExecutionRequestedDto work, CancellationToken stop)
        {
            using var interval = new PeriodicTimer(TimeSpan.FromSeconds(8));
            try
            {
                int progress = 20;
                while (await interval.WaitForNextTickAsync(stop))
                    await worker.InvokeAsync("ReportLeaseProgress", work.Subtask.Id, work.LeaseId,
                        Math.Min(85, ++progress), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        [SupportedOSPlatform("windows")]
        private async Task<OfflineResult> RunIsolatedAsync(PipelineParameters job, ExecutionRequestedDto work,
            DirectoryInfo source, PipelineBundle bundle, byte[]? media, CancellationToken stop)
        {
            var resources = Present(work.Subtask.ResourceRequirements);
            long ram = resources.RamBytes;
            Require(bundle.RequiredRam <= ram && ram <= 4 * GiB && resources.SafetyFactor is >= .50m and <= .80m);
            // Sharing limits are whole GiB on the desktop. Match the first eligible provider at or above
            // the 4 GiB default, including dispatch headroom. The billable envelope remains the lease RAM.
            long memory = Math.Max(4 * GiB, checked((long)Math.Ceiling(ram / resources.SafetyFactor / GiB) * GiB));
            Require(memory <= 5 * GiB && ram <= memory * resources.SafetyFactor);
            using var sandbox = AppContainerWorker.StartPipeline(memory);
            using var kill = stop.Register(sandbox.Stop);
            var errors = sandbox.Error.CopyToAsync(Stream.Null, stop);
            var root = sandbox.TempDirectory;
            var target = Directory.CreateDirectory(Path.Combine(root, "model"));
            foreach (var file in bundle.Files)
            {
                stop.ThrowIfCancellationRequested();
                var local = new FileInfo(Path.Combine(source.FullName, file.Name));
                Require((local.Attributes & FileAttributes.ReparsePoint) == 0 && local.Length == file.Bytes);
                local.CopyTo(Path.Combine(target.FullName, file.Name));
            }
            foreach (var field in job.Pipeline.Inputs.Where(f => f.Kind is "image" or "audio"))
            {
                if (field.Optional && !job.Inputs.ContainsKey(field.Name)) continue;
                var reference = Present(job.Inputs[field.Name].GetString());
                Require(ArtifactReference.TryParse(reference, out var file) && file.FileType == TaskUploadFileType.Input &&
                    file.InputName == field.Name);
                await GetAsync(_outsider, reference, 403);
                var access = await GetAsync(_provider, reference);
                var input = await http.GetByteArrayAsync(Local(access.GetProperty("downloadUrl").GetString()), stop);
                Require(input.Length <= field.MaxBytes && input.AsSpan().SequenceEqual(Present(media)));
                await File.WriteAllBytesAsync(Path.Combine(root, "input." + field.Kind), input, stop);
                job.Inputs[field.Name] = JsonSerializer.SerializeToElement(true);
            }
            var body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                threads = 2, job.Pipeline.Pipeline, job.Inputs, job.Pipeline.MaxNewTokens
            }, JsonSerializerOptions.Web);
            Require(body.Length < 4 << 20);
            var started = Stopwatch.GetTimestamp();
            await sandbox.Input.WriteAsync(body, stop);
            await sandbox.Input.WriteAsync("\n"u8.ToArray(), stop);
            await sandbox.Input.FlushAsync(stop);
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (await sandbox.Output.ReadAsync(chunk, stop) is int length && length > 0)
            {
                Require(buffer.Length + length <= (46 << 20) + 2);
                buffer.Write(chunk, 0, length);
            }
            await sandbox.Process.WaitForExitAsync(stop);
            await errors;
            if (sandbox.Process.ExitCode != 0 || buffer.Length == 0)
            {
                var category = FailureCategory(buffer);
                throw new InvalidDataException($"Offline {bundle.Architecture} failed with {category}, exit {sandbox.Process.ExitCode:X8}, peak {sandbox.PeakBytes >> 20} MiB of {memory >> 20} MiB.");
            }
            var response = JsonSerializer.Deserialize<JsonElement>(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
            Require(response.GetProperty("ok").GetBoolean());
            var active = response.GetProperty("seconds").GetDouble();
            Require(double.IsFinite(active) && active > 0 && active <= Stopwatch.GetElapsedTime(started).TotalSeconds);
            var peak = sandbox.PeakBytes;
            Require(peak > 0 && peak <= memory);
            var working = Math.Min(ram, peak);
            var metrics = new ExecutionMetricsDto
            {
                Device = "cpu", ComputeSeconds = active, DurationSeconds = active,
                MemoryGBytes = working / (double)GiB, WorkingBytes = working,
                InputUnits = response.TryGetProperty("inputUnits", out var inputUnits) ? inputUnits.GetInt32() : 0,
                OutputUnits = response.TryGetProperty("outputUnits", out var outputUnits) ? outputUnits.GetInt32() : 0
            };
            if (bundle.Tag == "image-text-to-text")
                Require(metrics.InputUnits > 0 && metrics.OutputUnits > 0 && metrics.OutputUnits <= job.Pipeline.MaxNewTokens);
            return new OfflineResult(response, metrics, peak, memory);
        }

        // Never forward an exception message, worker stderr, input or arbitrary model output.
        private static string FailureCategory(MemoryStream output)
        {
            if (output.Length is < 2 or > 256) return "NoDiagnostic";
            try
            {
                using var data = JsonDocument.Parse(output.GetBuffer().AsMemory(0, (int)output.Length));
                if (data.RootElement.ValueKind == JsonValueKind.Object &&
                    data.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                    error.GetString() is { } category && category is "MemoryError" or "RuntimeError" or
                        "OutOfMemoryError" or "PermissionError" or "FileNotFoundError" or "OSError" or "ImportError" or
                        "AttributeError" or "ModuleNotFoundError" or "TypeError" or "ValueError" or "KeyError" or
                        "IndexError" or "OverflowError" or "AssertionError" or "NotImplementedError")
                    return category;
            }
            catch (JsonException) { }
            return "OtherFailure";
        }

        private async Task<(OfflineOutput Output, byte[]? Bytes)> PublishOutputAsync(
            ExecutionRequestedDto work, ModelField field, JsonElement result)
        {
            if (field.Kind == "text")
                return (new OfflineOutput(field.Name, "Text", Present(result.GetProperty("text").GetString())), null);
            if (field.Kind == "json")
                return (new OfflineOutput(field.Name, "Json", result.GetProperty("json").GetRawText()), null);
            Require(field.Kind == "audio" && field.Format == "wav" && result.GetProperty("format").GetString() == "wav");
            var bytes = result.GetProperty("binary").GetBytesFromBase64();
            Require(bytes.Length is > 2048 and <= (32 << 20) && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8));
            Require(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)) is >= 8000 and <= 96000);
            Require(bytes.AsSpan(44).IndexOfAnyExcept((byte)0) >= 0);
            var address = new ArtifactAddress(work.Subtask.TaskId, work.Subtask.Id, TaskUploadFileType.Output, field.Name, "wav");
            var reference = await UploadAsync(_provider, address, bytes);
            return (new OfflineOutput(field.Name, "Binary", FileUrl: reference, Format: "wav"), bytes);
        }
    }
}
#endif
