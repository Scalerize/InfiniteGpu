using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

/// <summary>Serial, opt-in regression survey. Replay uses only bounded, public metadata
/// collected by the real HubClient. No model or worker is launched.</summary>
internal static class HubSurvey
{
    // Test inputs are separate from discovery. The application cannot infer
    // user consent to use a different published model or a scaling factor.
    internal sealed record Choice(string? Variant, Dictionary<string, string>? Components, PipelineAdapter? Adapter);

    internal static async Task RunAsync(string list, string directory, string[] options, CancellationToken ct,
        string? report = null)
    {
        if (options.Any(o => o is not ("--offline" or "--select-gguf" or "--choices" or "--component-heads" or "--rename")))
            throw new ArgumentException("Expected [--offline [--rename]] [--select-gguf] [--choices] [--component-heads].");
        bool offline = options.Contains("--offline");
        bool rename = options.Contains("--rename");
        if (rename && !offline) throw new ArgumentException("Renamed repositories are offline fixtures only.");
        var entries = (await File.ReadAllLinesAsync(list, ct)).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        if (entries.Length == 0 || !entries.All(HubRevision.ValidName)) throw new InvalidDataException("Invalid repository list.");
        var choices = options.Contains("--choices")
            ? JsonSerializer.Deserialize<Dictionary<string, Choice>>(
                await File.ReadAllBytesAsync(Path.Combine(directory, "choices.json"), ct), JsonSerializerOptions.Web)
            : null;
        if (choices != null && choices.Keys.Except(entries, StringComparer.Ordinal).Any())
            throw new InvalidDataException("Selections must match the test list.");
        Directory.CreateDirectory(directory);
        var output = report ?? (rename ? "renamed.jsonl" : offline ? "replay.jsonl" : "inspect.jsonl");
        await using var results = new StreamWriter(Path.Combine(directory, output));
        using var process = Process.GetCurrentProcess();
        for (int ordinal = 0; ordinal < entries.Length; ordinal++)
        {
            string original = entries[ordinal];
            string repository = rename ? $"relocated/source-{ordinal + 1:D3}" : original;
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            using var audit = new Audit(Path.Combine(directory, "metadata"), offline, repository,
                recordedRepository: rename ? original : null);
            using var hub = new HubClient(audit);
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes(false);
            long start = Stopwatch.GetTimestamp();
            string outcome;
            string[] tasks = [];
            string? architecture = null;
            string? reason = null;
            ModelAlternatives? alternatives = null;
            long modelBytes = 0;
            string? runtime = null;
            bool nativeDecoder = false;
            string[]? componentTasks = null;
            int blocks = 0;
            string? variant = null;
            Choice? choice = choices?.GetValueOrDefault(original);
            if (rename && choice?.Variant is { } location && location.StartsWith(original + "/", StringComparison.Ordinal))
                choice = choice with { Variant = repository + location[original.Length..] };
            IReadOnlyDictionary<string, string>? pins = null;
            try
            {
                var policy = new HubReadPolicy(Limit, Budget) { IncludeAlternatives = true };
                PipelineBundle bundle;
                try
                {
                    bundle = await hub.InspectAsync(repository, null, timeout.Token, policy);
                    if (choice != null) throw new InvalidDataException("A recovery selection obscures a working default.");
                }
                catch (ModelLoadException ex) when (ex.Alternatives != null)
                {
                    var hints = ex.Alternatives;
                    variant = choice?.Variant ?? (options.Contains("--select-gguf") && ex.Failure == ModelLoadFailure.SelectVariant
                        ? hints.Variants.FirstOrDefault(name => name.EndsWith("-Q4_K_M.gguf", StringComparison.OrdinalIgnoreCase))
                        : null);
                    if (choice == null && variant == null) throw;
                    if (variant != null && !hints.Variants.Contains(variant, StringComparer.Ordinal) ||
                        choice?.Adapter is { } adapter && hints.AdapterFiles?.Contains(adapter.File, StringComparer.Ordinal) != true)
                        throw new InvalidDataException("The selected file was not offered by the selector.");
                    if (variant != null && choice?.Components != null)
                    {
                        try
                        {
                            await hub.InspectAsync(variant, hints.Revision, timeout.Token, policy);
                            throw new InvalidDataException("The selected variant is already complete.");
                        }
                        catch (ModelLoadException missing) when (missing.Alternatives?.Components is { Length: > 0 }) { }
                    }
                    policy = ComponentSelection.Apply(policy, choice?.Components, choice?.Adapter);
                    bundle = await hub.InspectAsync(variant ?? repository, hints.Revision, timeout.Token, policy);
                }
                if (audit.Revision != bundle.Revision || bundle.Program == null || bundle.Network == null ||
                    bundle.Layout == null || bundle.Layout.Blocks.Length != bundle.Network.Blocks)
                    throw new InvalidDataException("Inspection returned an inconsistent layout.");
                if (options.Contains("--component-heads") && choice?.Components is { Count: > 0 } selected)
                    await audit.CheckComponentHeadsAsync(selected.Keys, timeout.Token);
                tasks = bundle.Program.Tasks;
                runtime = bundle.RequiredRuntime;
                nativeDecoder = bundle.Decoder != null;
                if (bundle.Program.ComponentTasks.Length != 0)
                    componentTasks = bundle.Program.ComponentTasks.Select(operation => operation.Name).ToArray();
                modelBytes = bundle.Bytes;
                pins = bundle.ComponentPins;
                architecture = bundle.Architecture;
                blocks = bundle.Network.Blocks;
                outcome = "inspected";
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or HttpRequestException or
                OperationCanceledException or ArgumentException or FormatException or JsonException or OverflowException)
            {
                ct.ThrowIfCancellationRequested();
                if (ex is ModelLoadException load)
                {
                    reason = load.Failure.ToString();
                    alternatives = load.Alternatives;
                }
                outcome = ex switch
                {
                    HttpRequestException e => $"HTTP {(int?)e.StatusCode}",
                    OperationCanceledException => "timeout",
                    NotSupportedException or InvalidDataException when !ex.Message.Contains("://") =>
                        ex.Message[..Math.Min(210, ex.Message.Length)],
                    _ => ex.GetType().Name
                };
            }
            process.Refresh();
            var result = new Inspection(repository, audit.Revision, audit.Tag, audit.Files, audit.Bytes, audit.Requests,
                (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                audit.Blocker ?? outcome, architecture, tasks, blocks, reason, alternatives, runtime, modelBytes,
                variant, pins, audit.Dependencies, choice)
            {
                NativeDecoder = nativeDecoder, ComponentTasks = componentTasks,
                CpuMilliseconds = (long)(process.TotalProcessorTime - cpu).TotalMilliseconds,
                AllocatedBytes = GC.GetTotalAllocatedBytes(false) - allocated,
                ResidentBytes = process.WorkingSet64,
                ProcessPeakBytes = process.PeakWorkingSet64
            };
            await results.WriteLineAsync(JsonSerializer.Serialize(result).AsMemory(), ct);
            await results.FlushAsync(ct);
            Console.WriteLine($"{repository} {audit.Revision?[..8]} {audit.Bytes}B {result.Outcome} {string.Join(',',tasks)}");
        }
    }

    private const int Limit = 16 << 20;
    private const int Budget = 48 << 20;
    private sealed record Inspection(string Repository, string? Revision, string? Tag, int Files, long Bytes,
        int Requests, long Milliseconds, string Outcome, string? Architecture, string[] Tasks, int Blocks,
        string? Reason, ModelAlternatives? Alternatives, string? Runtime, long ModelBytes, string? Variant,
        IReadOnlyDictionary<string, string>? ComponentPins, IReadOnlyDictionary<string, string> Dependencies,
        Choice? Selection)
    {
        public bool NativeDecoder { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string[]? ComponentTasks { get; init; }
        public long CpuMilliseconds { get; init; }
        public long AllocatedBytes { get; init; }
        public long ResidentBytes { get; init; }
        public long ProcessPeakBytes { get; init; }
    }

    internal sealed class Audit(string directory, bool offline, string repository, bool headersOnly = false,
        string? recordedRepository = null)
        : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        private readonly ConcurrentDictionary<Uri, string> _redirects = new();
        private readonly ConcurrentDictionary<string, long> _headers = new(StringComparer.Ordinal);
        private int _requests;
        private long _reserved;
        private long _bytes;
        public long Bytes => _bytes;
        public int Requests => _requests;
        public string? Revision { get; private set; }
        public ConcurrentDictionary<string, string> Dependencies { get; } = new(StringComparer.Ordinal);
        public string? Tag { get; private set; }
        public string? Blocker { get; private set; }
        public int Files { get; private set; }

        internal async Task CheckComponentHeadsAsync(IEnumerable<string> selections, CancellationToken ct)
        {
            // A first interactive selection resolves the current revision. Replay also
            // needs the public listing for this request, in addition to the pinned one.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var selection in selections)
            {
                string name = HubLocation.Parse(selection).Repository;
                if (!seen.Add(name)) continue;
                if (!Dependencies.TryGetValue(name, out string? pin))
                    throw new InvalidDataException("A selected component was not bound.");
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"https://huggingface.co/api/models/{name}/revision/main?blobs=true");
                using var response = await SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                if (!json.RootElement.TryGetProperty("sha", out var sha) || sha.GetString() != pin)
                    throw new InvalidDataException("The selected component has changed on the Hub.");
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            bool initial = !_redirects.TryGetValue(uri, out var path);
            var range = request.Headers.Range?.Ranges.Single();
            if (initial)
            {
                if (uri.Host != "huggingface.co" || uri.Scheme != "https" || request.Method != HttpMethod.Get)
                    throw new InvalidDataException("Survey requests must be public Hub reads.");
                path = uri.PathAndQuery;
            }
            bool manifest = path!.StartsWith("/api/models/", StringComparison.Ordinal);
            string[] parts = path.Split('?')[0].TrimStart('/').Split('/');
            string origin;
            if (manifest && parts is ["api", "models", var owner, var id, "revision", var version] &&
                (version == "main" || HubRevision.ValidCommit(version)))
            {
                origin = owner + "/" + id;
                if (!HubRevision.ValidName(origin) || origin != repository && (Revision == null || Dependencies.Count >= 32))
                    throw new InvalidDataException("Invalid Hub component selection.");
            }
            else if (!manifest && parts is [var org, var model, "resolve", var commit, _, ..])
            {
                origin = org + "/" + model;
                string? pinned = origin == repository ? Revision : Dependencies.GetValueOrDefault(origin);
                if (pinned == null || commit != pinned) throw new InvalidDataException("Unpinned component read.");
            }
            else throw new InvalidDataException("Unexpected Hub survey path.");
            if (range == null && !manifest && !path.EndsWith(".json", StringComparison.Ordinal) &&
                Path.GetFileName(path) is not ("spiece.model" or "sentencepiece.model" or "tokenizer.model"
                    or "merges.txt" or "vocab.txt" or "sentencepiece.bpe.model"))
                throw new InvalidDataException(Blocker = "Survey refused an unrecognized metadata file.");
            if (range != null && (range is not { From: >= 0, To: >= 0 } || range.To - range.From >= Limit))
                throw new InvalidDataException("Survey range limit reached.");
            if (headersOnly && range != null && (!path.EndsWith(".safetensors", StringComparison.Ordinal) ||
                range is not { From: 0, To: 7 } &&
                (range.From != 8 || !_headers.TryGetValue(path, out long header) || range.To != 7 + header)))
                throw new InvalidDataException("Capture check refused a request for parameter data.");
            // The real inspector sees only the alias. Translate at the offline storage boundary,
            // keeping external component names and the revision of each file unchanged.
            string lookup = path, storage = origin;
            bool relocated = offline && origin == repository && recordedRepository != null;
            if (relocated)
            {
                storage = recordedRepository!;
                string prefix = manifest ? "/api/models/" : "/";
                lookup = prefix + storage + path[(prefix.Length + repository.Length)..];
            }
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{lookup}@{range}")));
            string key = manifest ? storage.Replace('/', '_') + "-" + digest : digest;
            if (Interlocked.Increment(ref _requests) > 1024) throw new InvalidDataException("Survey request limit reached.");
            var file = Path.Combine(directory, key);
            byte[] data;
            long total;
            if (offline)
            {
                if (!File.Exists(file) || new FileInfo(file).Length is < 8 or > Limit + 8)
                    throw new InvalidDataException(Blocker = "Required metadata has not been recorded.");
                var bytes = await File.ReadAllBytesAsync(file, ct);
                total = BitConverter.ToInt64(bytes, 0);
                if (bytes.Length == 8 && total is -401 or -403 or -404)
                    return new HttpResponseMessage((HttpStatusCode)(-total)) { RequestMessage = request };
                data = bytes[8..];
                Reserve(data.Length);
                if (relocated && manifest)
                {
                    var listing = System.Text.Json.Nodes.JsonNode.Parse(data)!.AsObject();
                    foreach (var name in new[] { "id", "modelId" })
                        if (listing[name]?.GetValue<string>() == storage) listing[name] = repository;
                    data = JsonSerializer.SerializeToUtf8Bytes(listing);
                }
            }
            else
            {
                var response = await base.SendAsync(request, ct);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                    _redirects[new Uri(uri, location)] = path;
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                    {
                        // Only the status is needed. A private or gated response must not be recorded.
                        Directory.CreateDirectory(directory);
                        await File.WriteAllBytesAsync(file, BitConverter.GetBytes(-(long)response.StatusCode), ct);
                    }
                    return response;
                }
                using (response)
                {
                    var actual = response.Content.Headers.ContentRange;
                    if (range != null && (response.StatusCode != HttpStatusCode.PartialContent || actual?.Unit != "bytes" ||
                        actual.From != range.From || actual.To != range.To || actual.Length == null) ||
                        range == null && response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0)
                        throw new InvalidDataException("Survey refused an unexpected response.");
                    long? known = response.Content.Headers.ContentLength ?? (range?.To - range?.From + 1);
                    if (known is < 1 or > Limit) throw new InvalidDataException("Survey response exceeds its budget.");
                    await using var input = await response.Content.ReadAsStreamAsync(ct);
                    using var output = new MemoryStream((int)(known ?? 4096));
                    var buffer = new byte[16384];
                    while (await input.ReadAsync(buffer, ct) is var length && length > 0)
                    {
                        Reserve(length);
                        if (output.Length + length > (known ?? Limit)) throw new InvalidDataException("Unexpected response length.");
                        output.Write(buffer, 0, length);
                    }
                    data = output.ToArray();
                    if (known.HasValue && data.Length != known.Value) throw new InvalidDataException("Missing response bytes.");
                    total = actual?.Length ?? data.Length;
                    Directory.CreateDirectory(directory);
                    await using var saved = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
                    await saved.WriteAsync(BitConverter.GetBytes(total), ct);
                    await saved.WriteAsync(data, ct);
                }
            }

            Interlocked.Add(ref _bytes, data.Length);
            if (headersOnly && range is { From: 0, To: 7 })
            {
                var length = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(data);
                if (length is < 2 or > Limit || length > total - 8 || _headers.GetOrAdd(path, length) != length)
                    throw new InvalidDataException("Invalid or changing SafeTensors header.");
            }
            if (manifest)
            {
                using var metadata = JsonDocument.Parse(data);
                var root = metadata.RootElement;
                if (root.TryGetProperty("sha", out var sha) && HubRevision.ValidCommit(sha.GetString()))
                {
                    var pin = sha.GetString()!;
                    if (origin != repository)
                    {
                        if (Dependencies.GetOrAdd(origin, pin) != pin)
                            throw new InvalidDataException("A component changed within the inspection.");
                    }
                    else
                    {
                        if (Revision != null && Revision != pin) throw new InvalidDataException("The selected revision changed.");
                        Revision = pin;
                        if (root.TryGetProperty("pipeline_tag", out var tag)) Tag = tag.GetString();
                        if (root.TryGetProperty("siblings", out var files)) Files = files.GetArrayLength();
                    }
                }
            }
            var content = new ByteArrayContent(data);
            if (range != null) content.Headers.ContentRange = new ContentRangeHeaderValue(range.From!.Value, range.To!.Value, total);
            return new(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = content };
        }

        private void Reserve(int bytes)
        {
            if (Interlocked.Add(ref _reserved, bytes) > Budget)
                throw new InvalidDataException("Survey metadata budget reached.");
        }
    }
}
