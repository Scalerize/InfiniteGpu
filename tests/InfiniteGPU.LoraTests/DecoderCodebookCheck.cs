using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Node;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace InfiniteGPU.LoraTests;

/// <summary>Check the isolated prefill, codebook feedback and upload without decoding a waveform.</summary>
[SupportedOSPlatform("windows")]
internal static class DecoderCodebookCheck
{
    internal static async Task RunAsync(string folder, CancellationToken ct)
    {
        string model = Path.Combine(folder, "voice");
        var job = JsonSerializer.Deserialize<ClusterJob>(File.ReadAllBytes(Path.Combine(model, "feedback.json")))!;
        await CheckAsync(model, job, ct);
        await CheckAsync(model, job with
        {
            SequenceCount = 1, JsonLines = false, Layers = [new(0, job.Model.Config.NumHiddenLayers)]
        }, ct);
    }

    private static async Task CheckAsync(string model, ClusterJob job, CancellationToken ct)
    {
        var options = DecoderStorageFixture.Settings(job.Workload);
        await using var server = DecoderStorageFixture.CreateServer();
        await using var control = new Control(server, job.SequenceCount);
        server.MapPut("/devstoreaccount1/fixtures/{name}", control.StoreAsync);
        await server.StartAsync(ct);
        using var storage = new ProviderConnection(new("local", new Uri(server.Urls.Single())), options);
        var watch = Stopwatch.StartNew();
        var stages = job.Layers.Select(r => new StageDefinition(job.Model.Config, job.Workload, r)).ToArray();
        var isolated = await DecoderStorageFixture.OpenAsync(model, options, stages, true, ct);
        await using var pipeline = isolated.Pipeline;
        var sessions = isolated.Sessions;
        var leader = sessions[0];
        var ids = Enumerable.Range(0, job.SequenceCount).Select(_ => leader.Tokenizer!.Encode("v6 v7 v8")).ToArray();
        if (ids.Any(id => !id.AsSpan().SequenceEqual([1, 6, 7, 8, 31])))
            throw new InvalidDataException("Wrong codebook prefill.");
        double setup = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        int progress = 0;
        var usage = await CodebookGeneration.RunAsync(pipeline, job, ids, leader.OpenCodes, storage, control,
            (step, final) =>
            {
                if (step.Completed != ++progress || step.Total != ids.Length * job.MaxNewTokens ||
                    final != (progress % job.MaxNewTokens == 0))
                    throw new InvalidDataException("Invalid codebook progress.");
                return Task.CompletedTask;
            }, ct);
        if (!control.Finished || usage.PromptTokens != ids.Length * 5 ||
            usage.PromptTokensBySequence!.Any(n => n != 5) || usage.GeneratedTokens.Any(n => n != 5) ||
            usage.EndTokenIds!.Any(n => n.HasValue) || usage.FinishReasons.Any(reason => reason != "length"))
            throw new InvalidDataException("Unexpected codebook usage.");
        for (int row = 0; row < ids.Length; row++)
        {
            try
            {
                await using var file = leader.OpenCodes(row, job.MaxNewTokens);
                throw new InvalidDataException("Retained a delivered prediction.");
            }
            catch (FileNotFoundException) { }
        }
        Console.WriteLine($"PASS {sessions.Length} AppContainers, {ids.Length} receipts, " +
            $"startup {setup:F0} ms, predict+PUT {watch.Elapsed.TotalMilliseconds:F0} ms, " +
            $"peak {string.Join("/", sessions.Select(x => x.PeakBytes >> 20))} MiB");
    }

    private sealed class Control(WebApplication server, int count) : IMessageChannel
    {
        private MessageKind _next = MessageKind.SaveCodes;
        private int _row;
        private CodebookReceipt? _expected;
        private string Name => count == 1 ? "activation.igpa" : $"activation{_row}.igpa";
        public long SentBytes => 0;
        public long ReceivedBytes => 0;
        internal bool Finished => _row == count && _next == MessageKind.SaveCodes;

        public async Task<IResult> StoreAsync(string name, HttpRequest request)
        {
            if (_next != MessageKind.Codes || _expected != null || name != Name ||
                request.ContentLength != CodebookReceipt.Size(5, 3) || request.ContentType != "application/octet-stream" ||
                request.Headers["x-ms-blob-type"] != "BlockBlob" || request.Query["sig"] != "test")
                return Results.BadRequest();
            var data = new byte[(int)request.ContentLength.Value];
            await request.Body.ReadExactlyAsync(data, request.HttpContext.RequestAborted);
            if (!data.AsSpan(0, 5).SequenceEqual("IGPA\x01"u8) ||
                !MemoryMarshal.Cast<byte, int>(data.AsSpan(5, 24)).SequenceEqual([1, 1, 3, 2, 5, 3]))
                return Results.BadRequest();
            for (int i = 0; i < 5; i++)
                if (!MemoryMarshal.Cast<byte, int>(data.AsSpan(29 + 12 * i, 12)).SequenceEqual([1, 3, 4]))
                    return Results.BadRequest();
            _expected = new(_row, 5, data.Length, Convert.ToHexString(SHA256.HashData(data)));
            return Results.StatusCode(201);
        }

        public ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            if (_next != kind || _row >= count) throw new InvalidDataException("Unexpected feedback request.");
            if (kind == MessageKind.SaveCodes && bytes.IsEmpty) _next = MessageKind.Upload;
            else if (kind == MessageKind.Codes && _expected != null &&
                     JsonSerializer.Deserialize<CodebookReceipt>(bytes.Span, JsonSerializerOptions.Web) == _expected)
                _next = MessageKind.CodesAccepted;
            else throw new InvalidDataException("Invalid feedback receipt.");
            return ValueTask.CompletedTask;
        }

        public ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
        {
            if (_next == MessageKind.Upload)
            {
                string address = $"{server.Urls.Single()}/devstoreaccount1/fixtures/{Name}";
                var target = new UploadTarget(address + "?sig=test", address);
                var body = JsonSerializer.SerializeToUtf8Bytes(target, JsonSerializerOptions.Web);
                if (body.Length > maxBytes) throw new InvalidDataException("Insufficient control frame.");
                _next = MessageKind.Codes;
                return ValueTask.FromResult(new Message(MessageKind.Upload, body));
            }
            if (_next != MessageKind.CodesAccepted) throw new InvalidDataException("Unexpected feedback response.");
            _row++;
            _expected = null;
            _next = MessageKind.SaveCodes;
            return ValueTask.FromResult(new Message(MessageKind.CodesAccepted, []));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
