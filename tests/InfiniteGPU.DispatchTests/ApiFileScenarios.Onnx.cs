using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        // ONNX IR 8, opset 16. Two identities x -> h -> y on float32 [1,1], validated with onnx.checker.
        private static readonly byte[] Model = Convert.FromBase64String(
            "CAg6VAoQCgF4EgFoIghJZGVudGl0eQoQCgFoEgF5IghJZGVudGl0eRIEdGVzdFoTCgF4Eg4KDAgBEggKAggBCgIIAWITCgF5Eg4KDAgBEggKAggBCgIIAUIECgAQEA==");
        private static readonly byte[][] Stages =
        [
            Convert.FromBase64String("CAg6QgoQCgF4EgFoIghJZGVudGl0eRIEdGVzdFoTCgF4Eg4KDAgBEggKAggBCgIIAWITCgFoEg4KDAgBEggKAggBCgIIAUIECgAQEA=="),
            Convert.FromBase64String("CAg6QgoQCgFoEgF5IghJZGVudGl0eRIEdGVzdFoTCgFoEg4KDAgBEggKAggBCgIIAWITCgF5Eg4KDAgBEggKAggBCgIIAUIECgAQEA==")
        ];
        private static byte[] Tensor(float value)
        {
            var bytes = Convert.FromBase64String(
                "k05VTVBZAQB2AHsnZGVzY3InOiAnPGY0JywgJ2ZvcnRyYW5fb3JkZXInOiBGYWxzZSwgJ3NoYXBlJzogKDEsIDEpLCB9ICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgIAoAAIA/");
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(bytes.Length - 4), value);
            return bytes;
        }

        private static TemplateDefinition Onnx(string model) => new("onnx", model, [new("x", "binary", "npy")],
            [new("y", "binary", "npy")], MaxItems: 2);

        // The sender can even overstate the work of the identity fixture. Persist the
        // bounded hint as submitted, without creating an accelerator grant or price.
        private static readonly GraphWorkloadDto ClaimedWork = new(1L << 30, 1 << 20, 2, new(1L << 30, 0, 0, 0, 0))
            { FeedBytes = 4, OutputBytes = 4 };

        private static TaskResourceRequirementsDto Hinted(GraphWorkloadDto work) =>
            new() { KernelProfile = KernelProfileDto.WithWork(null, work) };

        private static void VerifyHint(ExecutionRequestedDto lease)
        {
            Require(lease.Subtask.ExecutionSpec?.KernelProfile?.Work == ClaimedWork &&
                lease.Subtask.ExecutionState?.AutomaticOnnx == null &&
                !lease.Subtask.ResourceRequirements.ReservesAccelerator());
        }

        private sealed record Reservation(long Ram, long Video, string? Price);
        private static readonly Func<AppDbContext, Guid, CancellationToken, Task<Reservation?>> OnnxReservation =
            EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken token) =>
                db.Tasks.Where(t => t.Id == id && t.UserId == Requester)
                    .Select(t => new Reservation(t.RequiredRamBytes, t.RequiredVideoMemoryBytes, t.PricingJson))
                    .SingleOrDefault());

        private async Task CheckReservationAsync(Guid taskId, int count, long binaryBytes, long requestedRam)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = Present(await OnnxReservation(db, taskId, ct));
            var price = FrozenPrice.Restore(Present(job.Price));
            long workload = (512L << 20) + Model.LongLength * 2;
            long floor = workload + 3 * binaryBytes;
            Require(job.Ram == Math.Max(requestedRam + binaryBytes, floor) &&
                job.Video == 0);
            Require(price.Profile == "cpu" && price.Limit == count &&
                price.RamBytes == (workload + binaryBytes) * count &&
                price.VideoBytes == 0);
        }

        private async Task AutomaticPlacementAsync()
        {
            var slots = await PostAsync(_general, "/v1/uploads", 200,
                new { files = new[] { new { field = "model", model = true, extension = "onnx" } } });
            var uploadGroup = slots.GetProperty("uploadGroup").GetGuid();
            var model = await PutAsync(slots.GetProperty("files")[0], Model);
            var definition = new TemplateDefinition("onnx", model.ToString("D"), [new("x", "json")], [new("y", "json")],
                Resources: new TaskResourceRequirementsDto { RamBytes = 16 * GiB });
            var inputs = new { x = new[] { new[] { 1 } } };
            foreach (var resources in new object[] { new { requiresGpu = true }, new { requiresNpu = true },
                         new { videoMemoryBytes = 1L << 30 }, new { automatic = false } })
            {
                var invalid = new { definition.Source, definition.Model, definition.Inputs, definition.Outputs, resources };
                var payload = new { uploadGroup, definition = invalid, run = new { inputs } };
                await PostAsync(_general, "/v1/quotes", 400, payload);
                await PostAsync(_general, "/v1/runs", 400, payload);
                await PostAsync(_owner, "/api/studios", 400, new { name = "Invalid", definition = invalid });
                await PostAsync(_owner, "/api/request-templates", 400, new { name = "Invalid", definition = invalid });
            }
            var quote = await PostAsync(_general, "/v1/quotes", 200, new { uploadGroup, definition, run = new { inputs } });
            Require(quote.GetProperty("profile").GetString() == "cpu");
            var run = new { inputs, quoteId = quote.GetProperty("quoteId") };
            var ticket = await PostAsync(_general, "/v1/runs", 202, new { uploadGroup, definition, run });
            var id = ticket.GetProperty("taskId").GetGuid();
            await CheckReservationAsync(id, 1, 0, 16 * GiB);
            // The whole request exceeds the worker's safety-adjusted RAM, so
            // admission issues a bounded compiler lease before cancellation.
            var compiler = await ReceiveAsync(id);
            Require(compiler.Subtask.ExecutionSpec?.RunMode == "compile" &&
                compiler.Subtask.ResourceRequirements is { RequiresGpu: false, RequiresNpu: false } assigned &&
                assigned.RamBytes == (long)(16 * GiB * assigned.SafetyFactor));
            await PostAsync(_general, $"/v1/runs/{id}/cancel", 200, new { });
            await ThrowsAsync<HubException>(() => CompleteAsync(compiler, Array.Empty<JsonElement>()));
            Console.WriteLine("PASS manual GPU, NPU, VRAM and placement flags refused on quotes, runs, studios and templates. CPU compiler lease retired on cancellation.");
        }

        private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        private static string Binding(ExecutionRequestedDto work) => Present(JsonSerializer.Deserialize<JsonElement>(
            work.Subtask.ParametersJson).GetProperty("inference").GetProperty("bindings")[0].GetProperty("fileUrl").GetString());

        private async Task BinaryResultAsync(ExecutionRequestedDto work, string field, string format, byte[] bytes)
        {
            var file = new ArtifactAddress(work.Subtask.TaskId, work.Subtask.Id, TaskUploadFileType.Output, field, format);
            await PostAsync(_outsider, "/api/tasks/upload-url", 403, file);
            var fileUrl = await UploadAsync(_provider, file, bytes);
            await CompleteAsync(work, new[] { new { tensorName = field, payloadType = "Binary", fileUrl, format, sha256 = Digest(bytes) } });
            await PostAsync(_provider, "/api/tasks/upload-url", 403, file);
        }

        internal async Task DirectOnnxAsync()
        {
            var request = new { files = new[]
            {
                new { field = "model", model = true, extension = "onnx" },
                new { field = "x", model = false, extension = "npy" },
                new { field = "x", model = false, extension = "npy" }
            } };
            await PostAsync(_restricted, "/v1/uploads", 403, request);
            var upload = await PostAsync(_general, "/v1/uploads", 200, request);
            var uploadGroup = upload.GetProperty("uploadGroup").GetGuid();
            var files = upload.GetProperty("files");
            var model = await PutAsync(files[0], Model);
            var definition = Onnx(model.ToString("D")) with
                { Resources = new TaskResourceRequirementsDto { RamBytes = 9 * GiB }, MaxCostUsd = .01m };
            var signature = await PostAsync(_general, "/v1/models/inspect", 200, definition);
            Require(signature.GetProperty("model").GetGuid() == model);
            foreach (var other in new[] { _sibling, _foreign })
                await PostAsync(other, "/v1/models/inspect", 422, definition);
            var ids = files.EnumerateArray().Skip(1).Select(slot => slot.GetProperty("uploadId").GetGuid()).ToArray();
            var items = ids.Select(uploadId => new { x = new { uploadId } }).ToArray();
            var body = new { definition, uploadGroup, run = new { items } };
            await PostAsync(_general, "/v1/quotes", 422, body);
            for (int i = 0; i < ids.Length; i++) await PutAsync(files[i + 1], Tensor(i + 1));
            await PostAsync(_general, "/v1/quotes", 422, new { definition, uploadGroup = Guid.NewGuid(), body.run });
            await PostAsync(_sibling, "/v1/runs", 422, body);
            foreach (var target in new object?[] { "Personal", "Mixed", 1, 2, null })
            {
                var invalid = new { definition, uploadGroup, body.run, target };
                await PostAsync(_general, "/v1/quotes", 400, invalid);
                await PostAsync(_general, "/v1/runs", 400, invalid);
            }
            var quote = await PostAsync(_general, "/v1/quotes", 200,
                new { definition = definition with { MaxCostUsd = .010m }, uploadGroup, body.run, target = "Network" });
            var standard = await PostAsync(_general, "/v1/quotes", 200,
                new { definition = definition with { Resources = null }, uploadGroup, body.run });
            Require(!quote.GetProperty("transfersBilled").GetBoolean() && quote.GetProperty("profile").GetString() == "cpu" &&
                standard.GetProperty("maximumUsd").GetString() == quote.GetProperty("maximumUsd").GetString());
            var quoteId = quote.GetProperty("quoteId").GetString();
            await PostAsync(_general, "/v1/runs", 409, new { definition, uploadGroup, run = new { inputs = items[0], quoteId } });
            var accepted = new { definition, uploadGroup, run = new { items, quoteId } };
            await PostAsync(_general, "/v1/runs", 409,
                new { definition = definition with { MaxCostUsd = .011m }, uploadGroup, accepted.run });
            var callers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
                PostAsync(_general, "/v1/runs", 202, accepted, "binary-batch")));
            var ticket = callers.Single(r => !r.GetProperty("replayed").GetBoolean());
            Require(callers.Select(r => r.GetProperty("taskId").GetGuid()).Distinct().Count() == 1);
            Require(quote.GetProperty("maximumUsd").GetString() == ticket.GetProperty("maximumUsd").GetString());
            var taskId = ticket.GetProperty("taskId").GetGuid();
            await CheckReservationAsync(taskId, items.Length, Tensor(1).Length, 9 * GiB);
            var replay = await PostAsync(_general, "/v1/runs", 202,
                new { definition = definition with { MaxCostUsd = .0100m }, uploadGroup, accepted.run,
                    target = "Network" }, "binary-batch");
            Require(replay.GetProperty("replayed").GetBoolean() && replay.GetProperty("taskId").GetGuid() == taskId);
            await PostAsync(_general, "/v1/runs", 422, body);
            await PostAsync(_general, "/v1/models/inspect", 422, definition);
            var modelPath = ArtifactReference.Create(uploadGroup, model, TaskUploadFileType.Model, "model", "onnx");
            var seen = new HashSet<int>();
            for (int i = 0; i < ids.Length; i++)
            {
                var work = await ReceiveAsync(taskId);
                Require(work.Subtask.ExecutionSpec?.KernelProfile == KernelRuntimeDto.Current.Profile);
                await ReadAsProviderAsync(modelPath, Model);
                var input = Binding(work);
                Require(ArtifactReference.TryParse(input, out var file));
                int position = Array.IndexOf(ids, file.SubtaskId);
                Require(position >= 0 && seen.Add(position));
                var bytes = Tensor(position + 1);
                await ReadAsProviderAsync(input, bytes);
                await GetAsync(_provider, (file with { SubtaskId = ids[1 - position] }).ToString(), 403);
                if (i == ids.Length - 1)
                {
                    await ThrowsAsync<HubException>(() => CompleteAsync(work, new[]
                        { new { tensorName = "y", payloadType = "Text", payload = "not a tensor" } }));
                    var wrong = new ArtifactAddress(taskId, work.Subtask.Id, TaskUploadFileType.Output, "y", "bin");
                    var otherFile = await UploadAsync(_provider, wrong, bytes);
                    await ThrowsAsync<HubException>(() => CompleteAsync(work, new[]
                        { new { tensorName = "y", payloadType = "Binary", fileUrl = otherFile, format = "bin", sha256 = Digest(bytes) } }));
                    // Owning an upload ticket is insufficient. A missing terminal object must
                    // leave the entire batch unpaid and the same lease eligible to finish.
                    var target = new ArtifactAddress(taskId, work.Subtask.Id, TaskUploadFileType.Output, "y", "npy");
                    var slot = await PostAsync(_provider, "/api/tasks/upload-url", 200, target);
                    var fileUrl = slot.GetProperty("blobUri").GetString();
                    await ThrowsAsync<HubException>(() => CompleteAsync(work, new[]
                        { new { tensorName = "y", payloadType = "Binary", fileUrl, format = "npy", sha256 = Digest(bytes) } }));
                    var pending = await GetAsync(_general, $"/v1/runs/{taskId}");
                    Require(!pending.GetProperty("terminal").GetBoolean() &&
                            pending.GetProperty("chargedUsd").ValueKind == JsonValueKind.Null);
                }
                await BinaryResultAsync(work, "y", "npy", bytes);
                await GetAsync(_provider, input, 403);
            }
            await GetAsync(_provider, modelPath, 403);
            var results = await ResultsAsync(_general, taskId, 2);
            for (int i = 0; i < ids.Length; i++)
            {
                var y = results[i].GetProperty("outputs").GetProperty("y");
                Require(y.GetProperty("format").GetString() == "npy");
                await DownloadAsync(y.GetProperty("url").GetString(), Tensor(i + 1));
            }
            await AutomaticPlacementAsync();
            Console.WriteLine("PASS ONNX CPU/GPU placement independent of price, ordered binary outputs, rejected inline, wrong-format and absent files.");
        }

        private async Task<Guid> PublishAsync(string name, TemplateDefinition definition)
        {
            var keyId = _restrictedId;
            var saved = await PostAsync(_owner, "/api/request-templates", 201, new { name, keyId, definition });
            var id = saved.GetProperty("id").GetGuid();
            await PostAsync(_owner, $"/api/request-templates/{id}/publish", 200, new { keyId, version = 1, revision = 1 });
            await GetAsync(_general, $"/v1/templates/{id}", 404);
            await GetAsync(_restricted, $"/v1/templates/{id}");
            return id;
        }

        internal async Task<(string Thread, Guid TaskId)> StudioOnnxAsync()
        {
            var model = await UploadAsync(_owner, new ArtifactAddress(Guid.NewGuid(), Guid.NewGuid(),
                TaskUploadFileType.Model, "model", "onnx"), Model);
            var definition = Onnx(model) with { MaxCostUsd = 1m, Resources = Hinted(ClaimedWork) };
            var malformed = definition with { Resources = Hinted(ClaimedWork with { Steps = 0 }) };
            await PostAsync(_owner, "/api/studios", 422, new { name = "Invalid workload", definition = malformed });
            await PostAsync(_owner, "/api/request-templates", 422, new { name = "Invalid workload", definition = malformed });
            // Persisted models must remain callable after the desktop sender goes offline.
            var live = definition with { Source = "python", Model = Guid.NewGuid().ToString("N") };
            await PostAsync(_owner, "/api/studios", 422, new { name = "Live program", definition = live });
            await PostAsync(_owner, "/api/request-templates", 422, new { name = "Live program", definition = live });
            var saved = await PostAsync(_owner, "/api/studios", 200, new { name = "Tensor lab", definition });
            var id = saved.GetProperty("id").GetGuid();
            var path = $"/api/studios/{id}";
            await GetAsync(_outsider, path, 404);
            var thread = await PostAsync(_owner, path + "/conversations", 200, new { title = "Tensor example" });
            path += "/conversations/" + thread.GetProperty("id").GetGuid();
            var bytes = Tensor(7);
            var address = new ArtifactAddress(id, Guid.NewGuid(), TaskUploadFileType.Input, "x", "npy");
            var input = await UploadAsync(_owner, address, bytes);
            await GetAsync(_provider, input, 403);
            var request = new { requestId = Guid.NewGuid(), position = 0, inputs = new { x = input } };
            var quote = await PostAsync(_owner, path + "/quote", 200, request);
            var result = await PostAsync(_owner, path + "/turns", 200,
                new { request.requestId, request.position, request.inputs, quoteId = quote.GetProperty("quoteId") });
            var task = result.GetProperty("taskId").GetGuid();
            var work = await ReceiveAsync(task);
            VerifyHint(work);
            Require(Binding(work) == input);
            await ReadAsProviderAsync(input, bytes);
            await ReadAsProviderAsync(model, Model);
            await BinaryResultAsync(work, "y", "npy", bytes);
            await GetAsync(_provider, input, 403);
            await GetAsync(_outsider, path, 404);
            await GetAsync(_outsider, path + "/turns/" + task, 404);
            var history = await GetAsync(_owner, path);
            await DownloadAsync(history.GetProperty("turns")[0].GetProperty("files")[0].GetProperty("url").GetString(), bytes);
            var completed = await GetAsync(_owner, path + "/turns/" + task);
            await DownloadAsync(completed.GetProperty("items")[0].GetProperty("outputs").GetProperty("y").GetProperty("url").GetString(), bytes);
            var report = path + "/turns/" + task + "/report";
            await PostAsync(_outsider, report, 404, new { });
            await PostAsync(_owner, path + "/turns/" + Guid.NewGuid() + "/report", 404, new { });
            foreach (var endpoint in new[] { report, "/api/account/deletion-requests" })
            {
                var requests = await Task.WhenAll(Enumerable.Range(0, 3)
                    .Select(_ => PostAsync(_owner, endpoint, 200, new { })));
                var key = requests.Select(r => r.GetProperty("id").GetGuid()).Distinct().Single();
                Require(key != Guid.Empty);
            }
            Console.WriteLine("PASS Studio reporting and deletion requests, concurrent replay and ownership.");
            Console.WriteLine("PASS Studio ONNX, private NumPy input, provider lease and binary result.");
            Console.WriteLine("PASS Studio and template reject malformed workload. Studio preserves the estimate without accelerator rights.");
            return (path, task);
        }

        internal Task PrimeSessionAsync() => GetAsync(_owner, "/api/api-activity");

        internal async Task VerifyRevokedSessionAsync(string thread)
        {
            await GetAsync(_owner, thread, 401);
            await GetAsync(_owner, "/api/keys", 401);
            await PostAsync(_owner, "/api/keys", 401, new { name = "Invalid session" });
            await PostAsync(_owner, "/api/account/deletion-requests", 401, new { });
            Console.WriteLine("PASS revoked session denied after reactivation, including key issuance and account review.");
        }

        internal async Task VerifyClosedStudioAsync(string thread, Guid taskId)
        {
            // The same JWT has just been used successfully. Cached sessions must not reopen an account.
            await GetAsync(_owner, thread, 401);
            await GetAsync(_owner, $"{thread}/turns/{taskId:D}", 401);
            await PostAsync(_owner, $"{thread}/turns/{taskId:D}/report", 401, new { });
            await PostAsync(_owner, "/api/account/deletion-requests", 401, new { });
            await GetAsync(_general, $"/v1/runs/{taskId:D}", 401);
            await GetAsync(_owner, "/api/keys", 401);
            await GetAsync(_outsider, thread, 404);
            Console.WriteLine("PASS inactive Studio account, cached session refused for attachments, outputs and both review routes.");
        }

        internal async Task TemplateOnnxAsync()
        {
            var source = new ArtifactAddress(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx");
            var model = await UploadAsync(_owner, source, Model);
            var definition = Onnx(model) with
            {
                MaxItems = 1,
                Partitioning = new PartitioningOptionsDto { Enabled = true, TargetStageMemoryBytes = 0, RequestedStageCount = 2 }
            };
            await PostAsync(_outsider, "/api/request-templates", 422, new { name = "Other", definition });
            var template = await PublishAsync("Partitioned model", definition);
            var path = $"/v1/templates/{template}";
            await PostAsync(_restricted, path + "/inputs", 409, new { field = "x", extension = "npy", version = 2 });
            await PostAsync(_restricted, path + "/inputs", 422, new { field = "x", extension = "png" });
            var slot = await PostAsync(_restricted, path + "/inputs", 200, new { field = "x", extension = "npy", version = 1 });
            var uploadId = await PutAsync(slot, Tensor(7));
            var inputs = new { x = new { uploadId } };
            var quote = await PostAsync(_restricted, path + "/quotes", 200, new { inputs, version = 1 });
            var ticket = await PostAsync(_restricted, path + "/runs", 202,
                new { inputs, version = 1, quoteId = quote.GetProperty("quoteId") }, "compiler");
            var taskId = ticket.GetProperty("taskId").GetGuid();
            await CheckReservationAsync(taskId, 1, Tensor(7).LongLength, 0);
            Require(ticket.GetProperty("maximumUsd").GetString() == quote.GetProperty("maximumUsd").GetString());
            var compiler = await ReceiveAsync(taskId);
            Require(compiler.Subtask.ExecutionSpec?.Partitioning?.TargetStageMemoryBytes == 0);
            Require(compiler.CompilerCapacities is { Length: > 0 } &&
                compiler.CompilerCapacities.Any(pc => pc.MemoryBytes >= GiB && pc.DiskBytes >= StageCapacityDto.RequiredDisk(Model.Length)));
            await ReadAsProviderAsync(model, Model);
            var stages = new List<ExecutionStageSubmissionDto>();
            for (int i = 0; i < Stages.Length; i++)
            {
                var stage = new ArtifactAddress(taskId, compiler.Subtask.Id, TaskUploadFileType.PlanStage, $"stage-{i}", "onnx");
                stages.Add(new ExecutionStageSubmissionDto
                {
                    Index = i, TopologyLevel = i, EstimatedPeakMemoryBytes = GiB, ModelSizeBytes = Stages[i].Length,
                    ModelBlobUri = await UploadAsync(_provider, stage, Stages[i]), ModelSha256 = Digest(Stages[i]),
                    IsTerminal = i == 1, PredecessorIndices = i == 1 ? [0] : [],
                    InputNames = [i == 0 ? "x" : "h"], OutputNames = [i == 0 ? "h" : "y"]
                });
            }
            var plan = new ExecutionPlanSubmissionDto
            {
                TaskId = taskId, CompilerSubtaskId = compiler.Subtask.Id, LeaseId = compiler.LeaseId,
                SourceModelSha256 = Digest(Model), Stages = stages
            };
            await PostAsync(_provider, $"/api/tasks/{taskId}/execution-plan", 200, plan);
            await CompleteAsync(compiler, Array.Empty<JsonElement>());
            var root = await ReceiveAsync(taskId);
            await ReadAsProviderAsync(stages[0].ModelBlobUri, Stages[0]);
            Require(root.CompilerCapacities == null && root.GraphBytes == GiB);
            Require(root.Subtask.ResourceRequirements!.RamBytes == OnnxMemory.Committed(GiB, false));
            await ReadAsProviderAsync(Binding(root), Tensor(7));
            byte[] hidden = [.. "IGT1"u8, 1, 0, 2, 0, 1, 0, 0, 0, 1, 0, 0, 0, .. BitConverter.GetBytes(7f)];
            await BinaryResultAsync(root, "h", "igt", hidden);
            var terminal = await ReceiveAsync(taskId);
            await ReadAsProviderAsync(stages[1].ModelBlobUri, Stages[1]);
            await ReadAsProviderAsync(Binding(terminal), hidden);
            await BinaryResultAsync(terminal, "y", "npy", Tensor(7));
            var results = await ResultsAsync(_restricted, taskId, 1);
            await DownloadAsync(results[0].GetProperty("outputs").GetProperty("y").GetProperty("url").GetString(), Tensor(7));
            Console.WriteLine("PASS ONNX published template, compiler, two stages, intermediate artifact and one final result.");
        }

        private async Task<Guid> StageTensorAsync(string key, string api, int version, float value)
        {
            var slot = await PostAsync(key, api + "/inputs", 200, new { field = "x", extension = "npy", version });
            Require(slot.GetProperty("version").GetInt32() == version);
            return await PutAsync(slot, Tensor(value));
        }

        internal async Task VersionedOnnxAsync()
        {
            var source = new ArtifactAddress(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx");
            var definition = Onnx(await UploadAsync(_owner, source, Model)) with { Resources = Hinted(ClaimedWork) };
            const string name = "Versioned ONNX";
            var keyId = _generalId;
            var saved = await PostAsync(_owner, "/api/request-templates", 201, new { name, keyId, definition });
            var template = saved.GetProperty("id").GetGuid();
            string manage = $"/api/request-templates/{template}", api = $"/v1/templates/{template}";
            await PostAsync(_owner, manage + "/publish", 200, new { keyId, version = 1, revision = 1 });
            var first = new { x = new { uploadId = await StageTensorAsync(_general, api, 1, 11) } };
            var change = new { name, keyId, definition = definition with { MaxItems = 1 }, revision = 2 };
            var update = await SendAsync(_owner, manage, 200, JsonContent.Create(change), null, HttpMethod.Patch);
            Require(update.GetProperty("version").GetInt32() == 2 && update.GetProperty("revision").GetInt32() == 3);
            await SendAsync(_owner, manage, 409, JsonContent.Create(change), null, HttpMethod.Patch);
            var active = await GetAsync(_general, api);
            Require(active.GetProperty("version").GetInt32() == 1 && active.GetProperty("maxItems").GetInt32() == 2);
            var original = await PostAsync(_general, api + "/quotes", 200, new { version = 1, inputs = first });

            // Change the version while keeping the key, then change only the key. Neither may inherit a staged file.
            await PostAsync(_owner, manage + "/publish", 200, new { keyId, version = 2, revision = 3 });
            await PostAsync(_general, api + "/runs", 409, new { version = 1, inputs = first });
            await PostAsync(_general, api + "/quotes", 422, new { version = 2, inputs = first });
            var second = new { x = new { uploadId = await StageTensorAsync(_general, api, 2, 22) } };
            await PostAsync(_general, api + "/quotes", 200, new { version = 2, inputs = second });
            await PostAsync(_owner, manage + "/publish", 200, new { keyId = _restrictedId, version = 2, revision = 4 });
            foreach (var other in new[] { _general, _sibling, _foreign })
            {
                await GetAsync(other, api, 404);
                await PostAsync(other, api + "/inputs", 404, new { field = "x", extension = "npy", version = 2 });
                await PostAsync(other, api + "/runs", 404, new { version = 2, inputs = second });
            }
            var signature = await GetAsync(_restricted, api);
            Require(signature.GetProperty("version").GetInt32() == 2 && signature.GetProperty("maxItems").GetInt32() == 1);
            await PostAsync(_restricted, api + "/quotes", 422, new { version = 2, inputs = second });
            var uploadId = await StageTensorAsync(_restricted, api, 2, 42);
            var inputs = new { x = new { uploadId } };
            await PostAsync(_restricted, api + "/runs", 409, new { version = 2, inputs, quoteId = original.GetProperty("quoteId") });
            var quote = await PostAsync(_restricted, api + "/quotes", 200, new { version = 2, inputs });
            var body = new { version = 2, inputs, quoteId = quote.GetProperty("quoteId") };
            var ticket = await PostAsync(_restricted, api + "/runs", 202, body, "versioned");
            var id = ticket.GetProperty("taskId").GetGuid();
            var poll = $"/v1/runs/{id}";
            Require(id != template && ticket.GetProperty("location").GetString() == poll &&
                ticket.GetProperty("templateId").GetGuid() == template && ticket.GetProperty("templateVersion").GetInt32() == 2 &&
                ticket.GetProperty("maximumUsd").GetString() == quote.GetProperty("maximumUsd").GetString() &&
                !ticket.GetProperty("replayed").GetBoolean());
            await GetAsync(_general, poll, 404);
            var waiting = await GetAsync(_restricted, poll);
            Require(!waiting.GetProperty("terminal").GetBoolean() && waiting.GetProperty("items").GetArrayLength() == 0);
            await PostAsync(_restricted, api + "/quotes", 422, new { version = 2, inputs });
            await PostAsync(_restricted, api + "/runs", 409, new { version = 2, inputs = second }, "versioned");

            var work = await ReceiveAsync(id);
            VerifyHint(work);
            var reference = Binding(work);
            Require(reference == ArtifactReference.Create(template, uploadId, TaskUploadFileType.Input, "x", "npy"));
            await ReadAsProviderAsync(source.ToString(), Model);
            await ReadAsProviderAsync(reference, Tensor(42));
            await BinaryResultAsync(work, "y", "npy", Tensor(42));
            await GetAsync(_provider, reference, 403);
            var replay = await PostAsync(_restricted, api + "/runs", 202, body, "versioned");
            Require(replay.GetProperty("replayed").GetBoolean() && replay.GetProperty("taskId").GetGuid() == id);
            var activity = await GetAsync(_owner, $"/api/api-activity?templateId={template}");
            var row = activity.GetProperty("items").EnumerateArray().Single();
            Require(row.GetProperty("taskId").GetGuid() == id && row.GetProperty("keyId").GetGuid() == _restrictedId &&
                row.GetProperty("templateVersion").GetInt32() == 2 && row.GetProperty("itemCount").GetInt32() == 1);
            var items = await ResultsAsync(_restricted, id, 1);
            var output = items[0].GetProperty("outputs").GetProperty("y");
            Require(output.GetProperty("format").GetString() == "npy");
            await DownloadAsync(output.GetProperty("url").GetString(), Tensor(42));
            Console.WriteLine("PASS /v1 ONNX version and key isolation, draft, quotes, single-use NumPy input, replay and binary output.");
            Console.WriteLine("PASS published template retains graph workload after revision, quote, admission and provider assignment.");
        }

        internal async Task MigratedOnnxAsync()
        {
            var template = Guid.NewGuid();
            var source = new ArtifactAddress(template, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx");
            var model = await UploadAsync(_owner, source, Model);
            // Keep the historical task in place to exercise the provider's source authorization across run IDs.
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var historical = new Entity.Task
                {
                    Id = template, Type = TaskType.Inference, UserId = Requester, Name = "Migrated ONNX",
                    OnnxModelBlobUri = model, FillBindingsViaApi = true, RequiredRamBytes = 9 * GiB, RequiredDiskBytes = GiB,
                    InferenceBindings = [new Entity.TaskInferenceBinding { TensorName = "x", PayloadType = InferencePayloadType.Binary }],
                    OutputBindings = [new Entity.TaskOutputBinding { TensorName = "y", PayloadType = InferencePayloadType.Binary, FileFormat = "npy" }]
                };
                var converted = TemplateStore.ConvertLegacy(historical, _generalId);
                var original = converted.Versions.Single();
                var json = Present(JsonNode.Parse(original.DefinitionJson)).AsObject();
                Require(original.Version == 1 && converted.LegacyTaskId == template &&
                    json["maxItems"]?.GetValue<int>() == 1024);
                json["maxItems"] = 1;
                Require(TemplateStore.ReadDefinition(json.ToJsonString(), 1, true).MaxItems == 1);
                // Migration 20261222094434 imported version 1 without this field. Keep that row immutable.
                Require(json.Remove("maxItems"));
                original.DefinitionJson = json.ToJsonString();
                Require(TemplateStore.ReadDefinition(original.DefinitionJson, 1, false).MaxItems == 1 &&
                    TemplateStore.ReadDefinition(original.DefinitionJson, 2, true).MaxItems == 1);
                db.Tasks.Add(historical);
                db.RequestTemplates.Add(converted);
                await db.SaveChangesAsync(ct);
            }

            var api = $"/v1/templates/{template}";
            await GetAsync(_sibling, api, 404);
            var detail = await GetAsync(_owner, $"/api/request-templates/{template}?version=1");
            Require(detail.GetProperty("definition").GetProperty("maxItems").GetInt32() == 1024);
            var signature = await GetAsync(_general, api);
            Require(signature.GetProperty("version").GetInt32() == 1 && signature.GetProperty("maxItems").GetInt32() == 1024 &&
                signature.GetProperty("source").GetString() == "onnx" && signature.GetProperty("inputs")[0].GetProperty("name").GetString() == "x" &&
                signature.GetProperty("outputs")[0].GetProperty("format").GetString() == "npy");
            var ids = new[] { await StageTensorAsync(_general, api, 1, 12), await StageTensorAsync(_general, api, 1, 34) };
            var items = ids.Select(uploadId => new { x = new { uploadId } }).ToArray();
            // Quote the historical limit without scheduling 1,024 jobs. The large batch reuses both files.
            foreach (int count in new[] { 1, 1024 })
            {
                var batch = Enumerable.Range(0, count).Select(i => items[i % items.Length]).ToArray();
                sql.Reset();
                var quote = await PostAsync(_general, api + "/quotes", 200, new { version = 1, items = batch });
                Require(quote.GetProperty("profile").GetString() == "cpu");
                var files = sql.Statements.Single(q => q.Contains("FROM [TemplateUploads]"));
                Require(files.Contains("[TemplateId]") && files.Contains("[ApiKeyId]") && files.Contains("[Version]") &&
                    files.Contains("[TaskId] IS NULL") && files.Contains("[ExpiresUtc]"));
            }
            await PostAsync(_general, api + "/quotes", 422, new { version = 1, items = Enumerable.Repeat(items[0], 1025) });
            var ticket = await PostAsync(_general, api + "/runs", 202, new { version = 1, items }, "migrated");
            var id = ticket.GetProperty("taskId").GetGuid();
            Require(id != template && ticket.GetProperty("templateId").GetGuid() == template);
            await CheckReservationAsync(id, items.Length, Tensor(12).Length, 9 * GiB);
            var seen = new HashSet<int>();
            var tensors = new[] { Tensor(12), Tensor(34) };
            var first = Guid.Empty;
            for (int i = 0; i < items.Length; ++i)
            {
                var work = await ReceiveAsync(id);
                if (i == 0) first = work.Subtask.Id;
                var reference = Binding(work);
                Require(ArtifactReference.TryParse(reference, out var file) && file.TaskId == template);
                var index = Array.IndexOf(ids, file.SubtaskId);
                Require(index >= 0 && seen.Add(index));
                await ReadAsProviderAsync(model, Model);
                await ReadAsProviderAsync(reference, tensors[index]);
                await BinaryResultAsync(work, "y", "npy", tensors[index]);
            }
            var results = await ResultsAsync(_general, id, 2);
            for (int i = 0; i < tensors.Length; ++i)
                await DownloadAsync(results[i].GetProperty("outputs").GetProperty("y").GetProperty("url").GetString(), tensors[i]);
            await RemovedOnnxRoutesAsync(template, first);
            Console.WriteLine("PASS migrated ONNX template, one file lookup for 1 and 1,024 examples, 1,025 rejected and ordered NumPy results.");
        }

        private async Task RemovedOnnxRoutesAsync(Guid templateId, Guid subtaskId)
        {
            // Real IDs and the original header distinguish a retired route from a missing task or missing credentials.
            var task = $"/api/inference/tasks/{templateId}";
            foreach (var (method, path) in new[]
            {
                (HttpMethod.Post, task), (HttpMethod.Post, task + "/batch"), (HttpMethod.Post, task + "/input-url"),
                (HttpMethod.Get, $"/api/inference/subtasks/{subtaskId}")
            })
            {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.Add("X-Api-Key", _general);
                if (method == HttpMethod.Post)
                    request.Content = JsonContent.Create(new { tensorName = "x", fileExtension = "npy" });
                using var response = await http.SendAsync(request, ct);
                if (response.StatusCode != HttpStatusCode.NotFound)
                    throw new InvalidOperationException($"Retired {method} {path} returned HTTP {(int)response.StatusCode}.");
                Require(response.Headers.Location is null &&
                    !(await response.Content.ReadAsStringAsync(ct)).Contains(_general, StringComparison.Ordinal));
            }
            Console.WriteLine("PASS all four retired /api/inference routes return HTTP 404.");
        }

        internal async Task DesktopAsync()
        {
            var taskId = Guid.NewGuid();
            var model = new ArtifactAddress(taskId, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx");
            var input = new ArtifactAddress(taskId, Guid.NewGuid(), TaskUploadFileType.Input, "x", "npy");
            var definition = Onnx(await UploadAsync(_owner, model, Model));
            var inputs = new { x = await UploadAsync(_owner, input, Tensor(3)) };
            foreach (var invalid in new[]
            {
                definition with { Inputs = [new(" ", "binary")] },
                definition with { Inputs = [new("x", "binary", Optional: true)] },
                definition with { Inputs = [new("x", "binary", Fixed: JsonSerializer.SerializeToElement("bad"))] },
                definition with { Inputs = [new("x", "text", Fixed: JsonSerializer.SerializeToElement(4))] },
                definition with { Outputs = [new("y", "binary"), new("y", "text")] },
                definition with { Outputs = [new("y", "invalid")] }
            })
                await PostAsync(_owner, "/api/request-templates", 422, new { name = "Invalid", definition = invalid });
            var body = new { taskId, definition, run = new { inputs } };
            await PostAsync(_general, "/v1/runs", 422, body);
            var quote = await PostAsync(_owner, "/api/model-runs/quote", 200, body);
            var request = new { taskId, definition, run = new { inputs, quoteId = quote.GetProperty("quoteId") } };
            var acceptance = await PostAsync(_owner, "/api/model-runs", 202, request, "desktop");
            Require(acceptance.GetProperty("taskId").GetGuid() == taskId);
            var replay = await PostAsync(_owner, "/api/model-runs", 202, request, "desktop");
            Require(replay.GetProperty("taskId").GetGuid() == taskId);
            await PostAsync(_owner, "/api/model-runs", 409, new { taskId, definition, run = new { inputs }, name = "changed" }, "desktop");
            var work = await ReceiveAsync(taskId);
            Require(work.Subtask.ExecutionSpec?.KernelProfile == null);
            await ReadAsProviderAsync(model.ToString(), Model);
            await ReadAsProviderAsync(input.ToString(), Tensor(3));
            await BinaryResultAsync(work, "y", "npy", Tensor(3));
            await GetAsync(_general, $"/v1/runs/{taskId}", 404);
            Console.WriteLine("PASS desktop quote, idempotency, invalid model fields and account versus key isolation.");
        }

        internal async Task PaginationAsync()
        {
            const int count = 33;
            var upload = await PostAsync(_general, "/v1/uploads", 200,
                new { files = new[] { new { field = "model", model = true, extension = "onnx" } } });
            var model = await PutAsync(upload.GetProperty("files")[0], Model);
            var definition = new TemplateDefinition("onnx", model.ToString("D"),
                [new("x", "json")], [new("y", "json")], MaxItems: count);
            var items = Enumerable.Range(0, count).Select(i => new { x = new[] { new[] { i } } }).ToArray();
            var ticket = await PostAsync(_general, "/v1/runs", 202, new { definition, run = new { items } });
            var taskId = ticket.GetProperty("taskId").GetGuid();
            for (int i = 0; i < count; ++i)
            {
                var work = await ReceiveAsync(taskId);
                var payload = JsonSerializer.Deserialize<JsonElement>(work.Subtask.ParametersJson)
                    .GetProperty("inference").GetProperty("bindings")[0].GetProperty("payload").GetString();
                await CompleteAsync(work, new[] { new { tensorName = "y", payloadType = "Json", payload } });
            }
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            sql.CaptureSelectTag = "ProgrammaticAccess.ResultsPage";
            var page = await ResultsAsync(_general, taskId, count: 32, next: 32);
            await sql.InspectPlanAsync("API result page", db, ct);
            for (int i = 0; i < page.GetArrayLength(); ++i)
                Require(page[i].GetProperty("outputs").GetProperty("y")[0][0].GetInt32() == i);
            sql.Reset();
            var tail = await GetAsync(_general, $"/v1/runs/{taskId}?offset=32");
            CheckPageSql();
            var last = tail.GetProperty("items").EnumerateArray().Single();
            Require(last.GetProperty("index").GetInt32() == 32 && last.GetProperty("outputs").GetProperty("y")[0][0].GetInt32() == 32);
            Require(tail.GetProperty("next").ValueKind == JsonValueKind.Null);
            sql.CaptureSelectTag = "ProgrammaticAccess.Runs";
            await GetAsync(_owner, "/api/api-activity");
            await sql.InspectPlanAsync("API activity", db, ct);
            Console.WriteLine("PASS ordered 33-row batch. One ticket and one result SQL read on both 32-row and 1-row pages.");
        }
    }
}
