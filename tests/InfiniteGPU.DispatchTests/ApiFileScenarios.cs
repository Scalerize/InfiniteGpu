using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.OnnxClusterTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task ApiFilesAsync(string script, string? flac)
    {
        await SeedAsync();
        await using var db = database.Open();
        Require(await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 5);
        await using var storage = await LocalStorage.StartAsync(script, _ct);
        var journal = new ApiJournal();
        await using var app = await StartHostAsync(new FakeGateway(), true, configure: cfg =>
        {
            cfg["TaskLimits:Pipelines:MaxTextToAudioBytes"] = "3000";
            cfg["TaskLimits:Pipelines:MaxAudioOutputSeconds"] = "240";
            cfg["TaskLimits:Onnx:MaxStages"] = "129";
            cfg["TaskLimits:Language:MaxContext"] = "16384";
        }, replace: services =>
        {
            services.RemoveAll<BlobServiceClient>();
            services.AddSingleton(storage.CreateClient());
            services.AddSingleton<ILoggerProvider>(journal);
            services.AddScoped<ModelCatalogReader>();
            services.RemoveAll<IModelCatalogReader>();
            services.AddScoped<IModelCatalogReader, OfflineCatalog>();
        });
        try
        {
            using var http = HostClient(app);
            await using var worker = Socket(app, Provider, "api-files");
            var api = new FileScenarios(http, storage.Port, app, worker, database.Sql, _ct);
            await api.ConnectAsync();
            await api.DirectOnnxAsync();
            await api.TemplateOnnxAsync();
            await api.VersionedOnnxAsync();
            await api.MigratedOnnxAsync();
            await api.PipelinesAsync(flac);
            await api.DesktopAsync();
            await api.PaginationAsync();
            await api.CooperativePaginationAsync();
            await api.JournalAsync(journal);
            var studio = await api.StudioOnnxAsync();
            await api.StudioChatAsync();
            await api.PrimeSessionAsync();
            await db.Users.Where(u => u.Id == Requester).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false), _ct);
            await api.VerifyClosedStudioAsync(studio.Thread, studio.TaskId);
            await db.Users.Where(u => u.Id == Requester).ExecuteUpdateAsync(s =>
                s.SetProperty(u => u.IsActive, true).SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString()), _ct);
            await api.VerifyRevokedSessionAsync(studio.Thread);
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private sealed partial class FileScenarios(HttpClient http, int port, WebApplication app, HubConnection worker,
        SqlTrace sql, CancellationToken ct)
    {
        private sealed record Assignment(ExecutionRequestedDto Work, HubConnection Connection, string Identity);
        private readonly Channel<Assignment> _work = Channel.CreateUnbounded<Assignment>();
        private readonly string _owner = Jwt(app, Requester);
        private readonly string _provider = Jwt(app, Provider);
        private readonly string _outsider = Jwt(app, Other);
        private string _general = "", _sibling = "", _foreign = "", _restricted = "";
        private Guid _generalId, _restrictedId;

        internal async Task ConnectAsync()
        {
            async Task<(Guid Id, string Secret)> IssueAsync(string user, string name, bool templatesOnly = false)
            {
                var response = await PostAsync(user, "/api/keys", 201, new { name, synthetic = true, templatesOnly });
                return (response.GetProperty("id").GetGuid(), Present(response.GetProperty("secret").GetString()));
            }
            (_generalId, _general) = await IssueAsync(_owner, "Direct");
            (_, _sibling) = await IssueAsync(_owner, "Other key");
            (_, _foreign) = await IssueAsync(_outsider, "Other account");
            (_restrictedId, _restricted) = await IssueAsync(_owner, "Templates", true);
            await JoinAsync(worker, Provider, _provider);
        }

        private async Task JoinAsync(HubConnection connection, string user, string identity)
        {
            connection.On<ExecutionRequestedDto>("OnExecutionRequested", work =>
            {
#if DISPATCH_REAL_PIPELINES
                if (work.ActivationLinks != null)
                    _incoming.TryAdd(work.Subtask.Id, ReceiveActivationAsync(work, connection));
#endif
                _work.Writer.TryWrite(new(work, connection, identity));
            });
            await connection.StartAsync(ct);
            await RegisterProviderAsync(connection, user);
        }

        internal bool DirectActivations { get; set; }
        internal int DecoderLimitMiB { get; set; }
        private Task RegisterProviderAsync(HubConnection connection, string user,
            long availableRam = 16 * GiB, long availableDisk = 32 * GiB) =>
            connection.InvokeAsync("JoinProfiledTasks", new HardwareCapabilitiesDto
            {
                ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol,
                DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows,
                KernelRuntime = KernelRuntimeDto.Current,
                Engines = new(WorkerEngineProfileDto.Revision)
                {
                    OnnxInference = true, AcceleratorsAllowed = false, Limits = new(16 * GiB, 0, 128 * GiB, null)
                },
                SupportsLanguage = DecoderLimitMiB > 0, LanguageMemoryBytes = DecoderLimitMiB > 0 ? (long)DecoderLimitMiB << 20 : availableRam,
                LanguageCacheBytes = DecoderLimitMiB > 0 ? 32 * GiB : 0, MemoryBandwidthGBps = 12,
                SupportsPipelines = true, PipelineRuntime = PipelineBundle.Runtime, DirectActivations = DirectActivations,
                ExecutionProvider = "cpu", TotalRamBytes = 16 * GiB, AvailableRamBytes = availableRam, CpuEstimatedTops = 8,
                TotalDiskBytes = 128 * GiB, AvailableDiskBytes = availableDisk, MaxConcurrentTasks = 1,
                NetworkDownloadMbps = 90, NetworkUploadMbps = 40, NetworkLatencyMs = 25
            }, ct);

        private Task<JsonElement> GetAsync(string token, string path, int expected = 200) =>
            SendAsync(token, path, expected, null, null);

        private Task<JsonElement> PostAsync<T>(string token, string path, int expected, T data, string? replay = null) =>
            SendAsync(token, path, expected, JsonContent.Create(data), replay);

        private async Task<JsonElement> SendAsync(string token, string path, int expected, HttpContent? body, string? replay,
            HttpMethod? method = null)
        {
            Require(path.StartsWith("/api/", StringComparison.Ordinal) || path.StartsWith("/v1/", StringComparison.Ordinal));
            using var request = new HttpRequestMessage(method ?? (body == null ? HttpMethod.Get : HttpMethod.Post), path);
            request.Content = body;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (replay != null) request.Headers.Add("Idempotency-Key", replay);
            using var response = await http.SendAsync(request, ct);
            if ((int)response.StatusCode != expected)
            {
                string reason = "";
                if ((DecoderLimitMiB > 0 || DirectActivations) && path.EndsWith("/quotes", StringComparison.Ordinal) &&
                    response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.UnprocessableEntity &&
                    await response.Content.ReadFromJsonAsync<JsonElement>(ct) is { ValueKind: JsonValueKind.Object } error &&
                    error.TryGetProperty("error", out var message) && message.ValueKind == JsonValueKind.String &&
                    message.GetString() is { } text && !text.Contains(token, StringComparison.Ordinal))
                    reason = " " + text;
                throw new InvalidOperationException($"Unexpected {request.Method} {path.Split('?')[0]} HTTP {(int)response.StatusCode}, expected {expected}.{reason}");
            }
            if (path.StartsWith("/v1/", StringComparison.Ordinal) && response.IsSuccessStatusCode)
                Require(response.Headers.CacheControl is { NoStore: true, Private: true });
            string payload = await response.Content.ReadAsStringAsync(ct);
            if (path != "/api/keys") Require(!payload.Contains(token, StringComparison.Ordinal));
            var data = string.IsNullOrEmpty(payload) ? default : JsonSerializer.Deserialize<JsonElement>(payload);
            if (response.StatusCode == HttpStatusCode.Accepted && path.StartsWith("/v1/", StringComparison.Ordinal))
                Require(response.Headers.Location?.OriginalString == data.GetProperty("location").GetString());
            return data;
        }

        // Storage requests have no bearer token. Only follow the URL of this scenario's disposable emulator.
        private Uri Local(string? url)
        {
            var uri = new Uri(Present(url), UriKind.Absolute);
            Require(uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port == port);
            return uri;
        }

        private async Task PutAsync(string? url, byte[] bytes)
        {
            using var put = new HttpRequestMessage(HttpMethod.Put, Local(url)) { Content = new ByteArrayContent(bytes) };
            put.Headers.Add("x-ms-blob-type", "BlockBlob");
            using var response = await http.SendAsync(put, ct);
            Require(response.StatusCode == HttpStatusCode.Created);
        }

        private async Task<Guid> PutAsync(JsonElement ticket, byte[] bytes)
        {
            Require(ticket.GetProperty("method").GetString() == "PUT" &&
                ticket.GetProperty("headers").GetProperty("x-ms-blob-type").GetString() == "BlockBlob" &&
                ticket.GetProperty("maxBytes").GetInt64() >= bytes.Length);
            await PutAsync(ticket.GetProperty("uploadUrl").GetString(), bytes);
            return ticket.GetProperty("uploadId").GetGuid();
        }

        private async Task<string> UploadAsync(string token, ArtifactAddress file, byte[] bytes)
        {
            var ticket = await PostAsync(token, "/api/tasks/upload-url", 200, file);
            Require(ticket.GetProperty("blobUri").GetString() == file.ToString());
            await PutAsync(ticket.GetProperty("uploadUri").GetString(), bytes);
            return file.ToString();
        }

        private async Task DownloadAsync(string? url, byte[] bytes)
        {
            using var response = await http.GetAsync(Local(url), ct);
            Require(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl is { NoStore: true });
            byte[] actual = await response.Content.ReadAsByteArrayAsync(ct);
            Require(bytes.SequenceEqual(actual));
        }

        private async Task ReadAsProviderAsync(string path, byte[] bytes)
        {
            await GetAsync(_outsider, path, 403);
            var grant = await GetAsync(_provider, path);
            await DownloadAsync(grant.GetProperty("downloadUrl").GetString(), bytes);
        }

        private async Task<ExecutionRequestedDto> ReceiveAsync(Guid taskId) => (await NextAsync(taskId)).Work;

        private async Task<Assignment> NextAsync(Guid taskId, HubConnection? wake = null)
        {
            await (wake ?? worker).InvokeAsync("BroadcastAvailableTasks", ct);
            var assignment = await _work.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(15), ct);
            var work = assignment.Work;
            Require(work.Subtask.TaskId == taskId && work.LeaseId != Guid.Empty);
            Require(!work.Subtask.ParametersJson.Contains("sig=", StringComparison.OrdinalIgnoreCase));
            await assignment.Connection.InvokeAsync("ReportLeaseProgress", work.Subtask.Id, work.LeaseId, 20, ct);
            return assignment;
        }

        private async Task CompleteAsync<T>(ExecutionRequestedDto work, T[] outputs, bool tokens = false)
        {
            await worker.InvokeAsync("SubmitResult", new SubmitResultDto
            {
                SubtaskId = work.Subtask.Id, LeaseId = work.LeaseId, CompletedAtUtc = DateTimeOffset.UtcNow,
                Metrics = new ExecutionMetricsDto
                {
                    DurationSeconds = 0.001, ComputeSeconds = 0.001, Device = "cpu", WorkingBytes = 1024,
                    InputUnits = tokens ? 1 : 0, OutputUnits = tokens ? 1 : 0
                },
                Outputs = outputs
            }, ct);
        }

        private async Task<JsonElement> ResultsAsync(string key, Guid id, int count, int? next = null)
        {
            var path = $"/v1/runs/{id}";
            foreach (var other in new[] { _sibling, _foreign })
            {
                await GetAsync(other, path, 404);
                await GetAsync(other, path + "/receipt", 404);
                await GetAsync(other, path + "/topology", 404);
                await PostAsync(other, path + "/cancel", 404, new { });
            }
            sql.Reset();
            var result = await GetAsync(key, path);
            Require(result.GetProperty("terminal").GetBoolean() && result.GetProperty("synthetic").GetBoolean());
            var items = result.GetProperty("items");
            Require(items.GetArrayLength() == count);
            Require(next.HasValue ? result.GetProperty("next").GetInt32() == next :
                result.GetProperty("next").ValueKind == JsonValueKind.Null);
            for (var i = 0; i < count; ++i) Require(items[i].GetProperty("index").GetInt32() == i);
            CheckPageSql();
            await PostAsync(key, path + "/cancel", 409, new { });
            await GetAsync(key, path + "/receipt");
            await GetAsync(key, path + "/topology");
            return items;
        }

        private void CheckPageSql()
        {
            var reads = sql.Statements.Where(q => q.Contains("ProgrammaticAccess.ResultsPage")).ToArray();
            Require(reads.Length == 1);
            Require(reads[0].Contains("[BillingKeyId]"));
            Require(reads[0].Contains("[ShardIndex]"));
            Require(reads[0].Contains("[ResultData]"));
            Require(sql.Statements.Count(q => q.Contains("ProgrammaticAccess.Ticket")) == 1);
            Require(reads[0].Contains("ORDER BY"));
            Require(reads[0].Contains("TOP(") && reads[0].Contains("[ShardIndex] >="));
            Require(reads[0].Contains("[UserId]"));
        }
    }
}
