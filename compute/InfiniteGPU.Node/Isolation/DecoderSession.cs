using System.Runtime.Versioning;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

internal sealed record DecoderInputs(string? Tokenizer = null, MediaInput[]? Media = null, IsolatedPhases? Phases = null);

/// <summary>Network connections and the credential-bearing provider cache stay outside the calculation process.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class DecoderSession : IAsyncDisposable
{
    private readonly AppContainerWorker _worker;
    private readonly DecoderChannel _channel;
    private readonly RemoteStage _stage;
    private readonly Task _errors;
    private readonly CancellationTokenRegistration _abort;
    internal IsolatedStatistics Initial { get; }
    internal int ProcessId => _worker.Process.Id;
    internal long PeakBytes => _worker.PeakBytes;
    internal void ReportMemory(long loadedBytes) =>
        NodeApplication.Write(new { worker = ProcessId, Stage.Definition.Layers, loadedBytes,
            peakCommitBytes = PeakBytes, estimatedBytes = Stage.Definition.PeakBytes });
    internal IDecoderStage Stage => _stage;
    internal IDecoderTokenizer? Tokenizer { get; }

    internal FileStream OpenCodes(int sequence, int frames)
    {
        var stage = _stage.Definition;
        if (!stage.First || stage.Config.Hybrid?.Feedback is not { } output ||
            frames < 1 || frames > stage.Workload.Frames || sequence < 0)
            throw new InvalidDataException("Unexpected codebook receipt.");
        string path = Path.Combine(_worker.TempDirectory, CodebookReceipt.FileName(sequence));
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unexpected codebook redirection.");
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 65536,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length == CodebookReceipt.Size(frames, output.Codes.Codebooks)) return source;
        source.Dispose();
        throw new InvalidDataException("Invalid codebook receipt size.");
    }

    private DecoderSession(AppContainerWorker worker, DecoderChannel channel, RemoteStage stage,
        IsolatedStatistics initial, Task errors, CancellationTokenRegistration abort, IDecoderTokenizer? tokenizer)
    {
        _worker = worker;
        _channel = channel;
        _stage = stage;
        Initial = initial;
        _errors = errors;
        _abort = abort;
        Tokenizer = tokenizer;
    }

    internal static Task<DecoderSession> StartAsync(ComputeOptions options, StageDefinition definition,
        IWeights source, CancellationToken ct, string? tokenizerDirectory = null) =>
        StartAsync(options, definition, async (directory, token) =>
        {
            await SafeTensorArchive.StageAsync(source, definition, directory, token);
            return new(tokenizerDirectory);
        }, ct);

    internal static async Task<DecoderSession> StartAsync(ComputeOptions options, StageDefinition definition,
        Func<string, CancellationToken, Task<DecoderInputs>> stageInputs, CancellationToken ct)
    {
        long memory = (long)options.MemoryCeilingMiB << 20;
        definition.Validate(memory);
        var worker = AppContainerWorker.StartDecoder(memory, options.Threads);
        var abort = ct.Register(worker.Stop);
        try
        {
            var errors = worker.Error.CopyToAsync(Stream.Null, CancellationToken.None);
            var (tokenizerDirectory, media, phases) = await stageInputs(worker.TempDirectory, ct);
            if (definition.Workload.PhaseWeights != (phases != null) || phases is { Capacity: <= 0 } or { Count: < 0 })
                throw new InvalidDataException("The private storage plan does not match the decoder assignment.");
            MediaInput.Validate(definition, media);
            if (media != null && tokenizerDirectory == null) throw new InvalidDataException("A media tokenizer is required.");
            if (tokenizerDirectory != null)
            {
                const string file = "tokenizer.json";
                await using var tokenizer = File.OpenRead(Path.Combine(tokenizerDirectory, file));
                if (tokenizer.Length == 0 || tokenizer.Length > memory)
                    throw new InvalidDataException("Tokenizer does not fit in the assigned worker memory.");
                await using var target = new FileStream(Path.Combine(worker.TempDirectory, file),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                await tokenizer.CopyToAsync(target, ct);
            }
            var channel = new DecoderChannel(worker.Output, worker.Input, phases);
            long checkpoint = definition.Workload.AdapterRank > 0
                ? DecoderCodec.CheckpointFrameBytes(new AdapterCheckpoint(definition).Length) : 0;
            int limit = checked((int)Math.Min(Array.MaxLength, Math.Min(memory,
                Math.Max(options.FrameLimit * 2L, checkpoint))));
            var assignment = new IsolatedAssignment(definition, tokenizerDirectory != null, limit, options.Threads,
                options.ProjectionDevice, options.DirectXMiB, options.DirectXLuid, media, phases?.Capacity ?? 0);
            await channel.SendJsonAsync(MessageKind.Assignment, assignment, ct);
            var initial = (await channel.ReceiveAsync(ClusterProtocol.ReportBytes, ct)).Read<IsolatedStatistics>(MessageKind.Ready);
            var stage = new RemoteStage(definition, channel, limit, lossless: true, order: channel.Order);
            var codec = tokenizerDirectory == null ? null : new IsolatedTokenizer(channel, limit, ct, media != null);
            return new(worker, channel, stage, initial, errors, abort, codec);
        }
        catch
        {
            await abort.DisposeAsync();
            worker.Dispose();
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    // The local test coordinator transfers ownership of sessions to the pipeline.
    internal IDecoderStage OwnedStage() => new Owned(this);
    private sealed class Owned(DecoderSession session) : IDecoderStage, IAdapterChannel
    {
        public StageDefinition Definition => session.Stage.Definition;
        public DecoderTrainingProfile TrainingProfile => session.Stage.TrainingProfile;
        public Task RestoreAsync(int version, Func<Stream, CancellationToken, Task> fill, CancellationToken ct) =>
            session.RestoreAsync(version, fill, ct);
        public Task<AdapterDigests> SaveAsync(int version, Stream destination, CancellationToken ct) =>
            session.SaveAsync(version, destination, ct);
        public ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct) =>
            session.Stage.RunAsync(request, ct);
        public ValueTask DisposeAsync() => session.DisposeAsync();
    }

    // Called after every collective operation and any outstanding snapshot have completed.
    internal async Task<IsolatedStatistics> StatisticsAsync(CancellationToken ct)
    {
        await _channel.SendAsync(MessageKind.Inventory, default, ct);
        return (await _channel.ReceiveAsync(ClusterProtocol.ReportBytes, ct)).Read<IsolatedStatistics>(MessageKind.Inventory);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stage.DisposeAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _worker.Process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { _worker.Stop(); }
        }
        finally
        {
            await _abort.DisposeAsync();
            _worker.Dispose();
            _channel.Order.Dispose();
            try { await _errors; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
    }
}
