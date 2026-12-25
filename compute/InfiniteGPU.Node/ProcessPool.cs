using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

/// <summary>Test coordinator. All compute is performed by independent node processes over the same outbound peer protocol.</summary>
internal sealed class ProcessPool : IAsyncDisposable
{
    private sealed class Slot
    {
        public string Ticket { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public TaskCompletionSource<IMessageChannel> Arrival { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Used;
        public Process? Child;
    }

    private readonly Slot[] _slots;
    private Task? _leader;
    internal IDecoderTokenizer? Tokenizer { get; private set; }
    private readonly TaskCompletionSource _shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebApplication _app;
    private readonly ComputeOptions _settings;
    private ProcessPool(int count, ComputeOptions settings)
    {
        _settings = settings;
        _slots = Enumerable.Range(0, count).Select(_ => new Slot()).ToArray();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory, Args = []
        });
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 0;
            k.Limits.MaxConcurrentConnections = count * 2 + 4;
            k.Listen(IPAddress.Loopback, 0);
        });
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapGet("/v1/peer/{index:int}", ConnectAsync);
    }

    private async Task ConnectAsync(HttpContext context, int index)
    {
        if (index < 0 || index >= _slots.Length || !context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var slot = _slots[index];
        var auth = context.Request.Headers.Authorization.ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes("Bearer " + slot.Ticket),
                Encoding.ASCII.GetBytes(auth)) || Interlocked.CompareExchange(ref slot.Used, 1, 0) != 0)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var socket = await context.WebSockets.AcceptWebSocketAsync();
        await using var channel = new SocketChannel(socket,
            TimeSpan.FromSeconds(_settings.OperationTimeoutSeconds), _settings.FrameLimit);
        slot.Arrival.TrySetResult(channel);
        await _shutdown.Task.ConfigureAwait(false);
    }

    public static async Task<ProcessPool> StartAsync(IConfiguration config, ComputeOptions options,
        int count, CancellationToken ct, string? tokenizerDirectory = null)
    {
        if (count < 1 || count > Environment.ProcessorCount * 2)
            throw new ArgumentOutOfRangeException(nameof(count), "Too many local worker processes.");
        var pool = new ProcessPool(count, options);
        try
        {
            await pool._app.StartAsync(ct);
            var origin = new UriBuilder(pool._app.Urls.Single()) { Scheme = "ws" }.Uri;
            // Child processes run from the binary directory, which can differ from the launch directory.
            string root = Path.GetFullPath(config["cache"] ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniteGPU", "Weights", "local"));
            for (int i = 0; i < count; i++)
            {
                var socket = new Uri(origin, $"v1/peer/{i}");
                var cache = Path.Combine(root, $"worker-{i}");
                if (i == 0 && tokenizerDirectory != null)
                    pool._leader = pool.LeadAsync(socket, cache, tokenizerDirectory, ct);
                else await pool.LaunchAsync(i, socket, cache, options.ProjectionDevice, ct);
            }
            return pool;
        }
        catch
        {
            await pool.DisposeAsync();
            throw;
        }
    }

    // The local harness matches marketplace topology: one AppContainer per participant.
    // The coordinator owns the leader's private tokenizer pipe in addition to the loopback transport.
    private async Task LeadAsync(Uri endpoint, string cache, string directory, CancellationToken ct)
    {
        var slot = _slots[0];
        try
        {
            await WorkerHost.ConnectAsync(endpoint, slot.Ticket, cache, _settings.ForPeer(_slots.Length), ct,
                directory, tokenizer => Tokenizer = tokenizer);
        }
        catch (Exception ex)
        {
            slot.Arrival.TrySetException(ex);
            throw;
        }
    }

    private async Task LaunchAsync(int i, Uri endpoint, string cache, string device, CancellationToken ct)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing executable path.");
        var start = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(ProcessPool).Assembly.Location);
        foreach (var arg in new[] { "join", "--connect", endpoint.AbsoluteUri, "--cache", cache, "--device", device,
                     "--Compute:MemoryCeilingMiB", _settings.MemoryCeilingMiB.ToString(),
                     "--Compute:DirectXMiB", Math.Max(1, _settings.DirectXMiB / _slots.Length).ToString(),
                     "--Compute:WeightCacheMiB", _settings.WeightCacheMiB.ToString(),
                     "--Compute:Threads", _settings.Threads.ToString(),
                     "--Compute:ChunkKiB", _settings.ChunkKiB.ToString(),
                     "--Compute:MaxFrameMiB", _settings.MaxFrameMiB.ToString(),
                     "--Compute:OperationTimeoutSeconds", _settings.OperationTimeoutSeconds.ToString() })
            start.ArgumentList.Add(arg);
        if (_settings.DirectXLuid is { } luid)
        {
            start.ArgumentList.Add("--Compute:DirectXLuid");
            start.ArgumentList.Add(luid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        var slot = _slots[i];
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.Exited += (_, _) => slot.Arrival.TrySetException(new IOException("Peer exited before pairing."));
        if (!process.Start()) throw new IOException("Unable to start a local worker.");
        slot.Child = process;
        await process.StandardInput.WriteLineAsync(slot.Ticket.AsMemory(), ct);
        process.StandardInput.Close();
    }

    public async Task<RemoteStage[]> LoadAsync(DecoderConfig model, Workload job, PipelinePlacement placement,
        WeightCatalog catalog, CancellationToken ct)
    {
        if (placement.Stages.Count != _slots.Length) throw new InvalidOperationException("Incomplete placement.");
        var results = await Task.WhenAll(_slots.Select((slot, index) => SendStageAsync(slot, index, ct)));
        NodeApplication.Write(new
        {
            sourceBytes = catalog.UniqueBytes,
            assignedBytes = results.Sum(r => r.Report.AssignedBytes),
            transferredBytes = results.Sum(r => r.Report.TransferredBytes),
            workers = results.Select(x => new { x.Ready, x.Report })
        });
        return results.Select(r => r.Stage).ToArray();

        async Task<(RemoteStage Stage, PeerReady Ready, TransferReport Report)> SendStageAsync(
            Slot slot, int index, CancellationToken cancellationToken)
        {
            var channel = await slot.Arrival.Task.WaitAsync(TimeSpan.FromSeconds(_settings.ConnectTimeoutSeconds), cancellationToken);
            var offer = (await channel.ReceiveAsync(4096, cancellationToken)).Read<PeerHello>(MessageKind.Offer);
            var definition = new StageDefinition(model, job, placement.Stages[index].Layers);
            int? expected = index == 0 && _leader != null ? Environment.ProcessId : slot.Child?.Id;
            if (offer.ProtocolVersion != 1 || offer.ProcessId != expected || offer.Threads <= 0 ||
                offer.ChunkBytes < 4096 || offer.MaxFrame < offer.ChunkBytes)
                throw new InvalidOperationException("Invalid worker offer.");
            definition.Validate(offer.MaxMemory);
            var manifest = catalog.ForStage(definition);
            var maxFrame = Math.Min(offer.MaxFrame, _settings.FrameLimit);
            var report = await StageTransfer.SendAsync(channel, manifest, catalog, maxFrame,
                Math.Min(_settings.ChunkBytes, offer.ChunkBytes), cancellationToken);
            var ready = (await channel.ReceiveAsync(4096, cancellationToken)).Read<PeerReady>(MessageKind.Ready);
            if (ready.ProcessId != offer.ProcessId || ready.LocalWeights != manifest.DistinctBytes)
                throw new InvalidDataException("Stage load was not acknowledged.");
            return (new RemoteStage(definition, channel, maxFrame), ready, report);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.TrySetResult();
        await Task.WhenAll(_slots.Where(s => s.Child is not null).Select(async slot =>
        {
            using var child = slot.Child!;
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException)
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync();
            }
        }));
        try { if (_leader != null) await _leader; }
        finally
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
