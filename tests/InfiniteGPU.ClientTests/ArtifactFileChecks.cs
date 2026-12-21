using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Desktop;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Updates;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

internal static partial class ArtifactChecks
{
    private static readonly byte[] Bytes = Encoding.UTF8.GetBytes("synthetic tensor");

    private sealed class StorageHandler : HttpMessageHandler
    {
        internal string? Fault { get; set; }
        internal TaskCompletionSource Blocked { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }
        internal bool InvalidRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (request.RequestUri != new Uri(Target(Key)) || request.Method != HttpMethod.Get ||
                request.Headers.Authorization != null || request.Headers.Contains("Cookie")) InvalidRequest = true;
            if (Fault == "secret") throw new HttpRequestException(Target(Key));
            var content = Fault switch
            {
                "empty" => (HttpContent)new ByteArrayContent([]),
                "blocked" => new StreamContent(new Paused(Blocked)),
                _ => new ByteArrayContent(Bytes)
            };
            if (Fault == "truncated") content.Headers.ContentLength = Bytes.Length + 1;
            if (Fault == "oversized") content.Headers.ContentLength = 1L + int.MaxValue;
            if (Fault == "compressed") content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(new HttpResponseMessage(Fault switch
            {
                "redirect" => HttpStatusCode.Redirect, "range" => HttpStatusCode.PartialContent, _ => HttpStatusCode.OK
            }) { RequestMessage = request, Content = content });
        }
    }

    private sealed class Paused(TaskCompletionSource blocked) : MemoryStream(Bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return await base.ReadAsync(buffer, cancellationToken);
            blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class Policy : IAttachmentPolicy
    {
        public int Calls { get; private set; }
        public string? Fault { get; set; }
        public string? Destination { get; set; }
        public bool InvalidRequest { get; private set; }
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SaveAsync(string path, Uri origin)
        {
            Calls++;
            if (!File.Exists(path) || Path.GetExtension(path) != ".npy" ||
                origin.AbsoluteUri != Target(Key).Split('?')[0]) InvalidRequest = true;
            if (Fault == "race")
            {
                if (File.Exists(Destination!)) File.Move(Destination!, path + ".scanned");
                File.WriteAllText(Destination!, "a different file");
            }
            if (Fault == "alter") File.AppendAllText(path, "modified by a scanner");
            if (Fault == "reject") throw new UnauthorizedAccessException("Synthetic policy refusal.");
            if (Fault == "pause")
            {
                Paused.TrySetResult();
                return Resume.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            return Task.CompletedTask;
        }

        public Task OpenInstallerAsync(string path, Uri origin, nint owner) =>
            throw new InvalidOperationException("An artifact may not execute.");
    }

    private static JsonObject Request(Guid id) => new() { ["id"] = id.ToString("D"), ["reference"] = Key.ToString() };
    private static JsonObject Cancel(Guid id) => new() { ["id"] = id.ToString("D") };

    private static async Task FilesAsync(CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-ArtifactChecks-");
        try
        {
            var destination = Path.Combine(root.FullName, "data.npy");
            var api = new Api();
            using var client = LocalApi(api);
            var transport = new StorageHandler();
            using var storage = new HttpClient(transport);
            var scanner = new Policy { Destination = destination };
            var resolver = new SyntheticBackground(client, Secret, Storage);
            await using var window = new MainWindow(resolver, storage, scanner);
            var id = Guid.NewGuid();
            var choose = new TaskCompletionSource<SaveLocation?>(TaskCreationOptions.RunContinuationsAsynchronously);
            FileSavePicker.Choose = () => choose.Task;
            var open = window.SaveAsync(Request(id));
            Check((await window.SaveAsync(Request(Guid.NewGuid())))?.GetValue<string>() == "busy",
                "Multiple pickers opened simultaneously.");
            await window.CancelAsync(Cancel(Guid.NewGuid()));
            Check(!open.IsCompleted, "An unrelated cancellation stopped this picker.");
            await window.CancelAsync(Cancel(id));
            choose.SetResult(new SaveLocation(destination));
            Check((await open.WaitAsync(ct))?.GetValue<string>() == "canceled" && api.Calls == 0 &&
                transport.Calls == 0 && !File.Exists(destination), "Ignoring cancellation while selecting a file.");

            async Task ExpectAsync(string expected, string? chosen = null, JsonNode? command = null)
            {
                FileSavePicker.Choose = () => Task.FromResult(chosen == null ? null : new SaveLocation(chosen));
                var result = await window.SaveAsync(command ?? Request(id)).WaitAsync(ct);
                Check(result?.GetValue<string>() == expected, "Unexpected native file selection result.");
            }
            await ExpectAsync("canceled");
            await ExpectAsync("invalid", destination + ".exe");
            await ExpectAsync("unsupported", destination, new JsonArray());
            await ExpectAsync("unsupported", destination, Request(Guid.Empty));
            await ExpectAsync("unsupported", destination, new JsonObject { ["id"] = id, ["reference"] = Target(Key) });
            await ExpectAsync("unsupported", destination, new JsonObject { ["id"] = id.ToString("D"),
                ["reference"] = Key.ToString(), ["path"] = destination });
            File.WriteAllText(destination, "existing");
            await ExpectAsync("exists", destination);
            Check(File.ReadAllText(destination) == "existing" && api.Calls == 0, "Existing data changed or resolved.");
            File.Delete(destination);

            async Task FinishAsync(string expected)
            {
                await window.Finished.WaitAsync(ct);
                var events = window.Events.ToArray();
                window.Events.Clear();
                Check(events.Length > 0 && events.All(s => !s.Contains(Secret) && !s.Contains(root.Name) &&
                    !s.Contains(Storage) && !s.Contains("reference")), "Sensitive progress event.");
                foreach (var message in events)
                {
                    using var json = JsonDocument.Parse(message);
                    var e = json.RootElement;
                    Check(e.GetProperty("id").GetGuid() == id && e.EnumerateObject()
                        .All(p => p.Name is "id" or "phase" or "received" or "total"), "Progress event contains private data.");
                }
                Check(JsonNode.Parse(events[^1])?["phase"]?.GetValue<string>() == expected &&
                    events.Count(s => !s.Contains("downloading")) == 1,
                    $"Unexpected terminal state for {transport.Fault ?? scanner.Fault ?? "normal"}.");
            }

            foreach (var issue in new[] { "secret", "empty", "compressed", "redirect", "range", "oversized", "truncated", "alter", "reject" })
            {
                id = Guid.NewGuid();
                scanner.Fault = transport.Fault = issue;
                await ExpectAsync("started", destination);
                await FinishAsync("failed");
                Check(!root.EnumerateFileSystemInfos().Any(), "An unsuccessful transfer left a file on disk.");
            }

            id = Guid.NewGuid();
            scanner.Fault = null;
            transport.Fault = "blocked";
            await ExpectAsync("started", destination);
            await transport.Blocked.Task.WaitAsync(ct);
            await window.CancelAsync(Cancel(Guid.NewGuid()));
            await ExpectAsync("busy", destination, Request(Guid.NewGuid()));
            Check(!window.Finished.IsCompleted, "An unrelated cancellation stopped an active file.");
            await window.CancelAsync(Cancel(id));
            await window.CancelAsync(Cancel(id));
            await FinishAsync("canceled");
            Check(!root.EnumerateFileSystemInfos().Any(), "A canceled transfer left partial data.");

            id = Guid.NewGuid();
            transport.Fault = null;
            scanner.Fault = "pause";
            await ExpectAsync("started", destination);
            await scanner.Paused.Task.WaitAsync(ct);
            Check(!File.Exists(destination), "An unverified file appeared at its destination.");
            await window.CancelAsync(Cancel(id));
            scanner.Resume.TrySetResult();
            await FinishAsync("canceled");
            Check(!root.EnumerateFileSystemInfos().Any(), "Canceled Windows inspection left data on disk.");

            id = Guid.NewGuid();
            scanner.Fault = "race";
            await ExpectAsync("started", destination);
            await FinishAsync("failed");
            Check(File.Exists(destination) && File.ReadAllText(destination) == "a different file",
                "A file created while Windows inspected the artifact was overwritten or deleted.");
            File.Delete(destination);

            id = Guid.NewGuid();
            scanner.Fault = null;
            var previous = scanner.Calls;
            using var bridge = new WebViewCommunicationService();
            var view = new WebView2();
            await bridge.AttachAsync(view);
            window.Register(bridge);
            view.CoreWebView2!.Receive(JsonSerializer.Serialize(new { type = "method", requestId = "1", name = "files:save", payload = Request(id) }));
            await FinishAsync("saved");
            Check(view.CoreWebView2.Responses.TryDequeue(out var reply) && reply.Contains("\"payload\":\"started\"") &&
                !reply.Contains(Secret) && !reply.Contains(root.Name), "The picker result leaked a path or credential.");
            Check(File.ReadAllBytes(destination).SequenceEqual(Bytes) && scanner.Calls == previous + 1 && !scanner.InvalidRequest &&
                !api.BadRequest && !transport.InvalidRequest && root.EnumerateFileSystemInfos().Count() == 1,
                "Invalid Windows policy invocation, leaked bearer or corrupt transfer.");
            File.Delete(destination);

            var shuttingDown = new MainWindow(resolver, storage, scanner);
            transport.Fault = "blocked";
            transport.Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Check((await shuttingDown.SaveAsync(Request(Guid.NewGuid())))?.GetValue<string>() == "started", "Shutdown setup failed.");
            await transport.Blocked.Task.WaitAsync(ct);
            await shuttingDown.DisposeAsync().AsTask().WaitAsync(ct);
            Check(!root.EnumerateFileSystemInfos().Any(), "Shutdown left incomplete data.");
            var closingPicker = new MainWindow(resolver, storage, scanner);
            var delayed = new TaskCompletionSource<SaveLocation?>(TaskCreationOptions.RunContinuationsAsynchronously);
            FileSavePicker.Choose = () => delayed.Task;
            int calls = api.Calls;
            var closing = closingPicker.SaveAsync(Request(Guid.NewGuid()));
            await closingPicker.DisposeAsync().AsTask().WaitAsync(ct);
            delayed.TrySetResult(new SaveLocation(destination));
            Check((await closing.WaitAsync(ct))?.GetValue<string>() == "canceled" && api.Calls == calls &&
                !root.EnumerateFileSystemInfos().Any(), "A late picker response survived shutdown.");
            Console.WriteLine("PASS native picker races, no overwrite, cancel before selection and in flight, shutdown, Windows policy and bounded streaming.");
        }
        finally
        {
            FileSavePicker.Choose = () => Task.FromResult<SaveLocation?>(null);
            // Only the fresh synthetic directory created above is eligible for cleanup.
            if (root.Name.StartsWith("InfiniteGPU-ArtifactChecks-", StringComparison.Ordinal) &&
                root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                root.Delete(recursive: true);
        }
    }
}
