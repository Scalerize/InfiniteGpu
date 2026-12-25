using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Node;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace InfiniteGPU.LoraTests;

/// <summary>Replay a local NativeTests media-prompt-checks witness in two independent AppContainers.</summary>
[SupportedOSPlatform("windows")]
internal static class DecoderMediaCheck
{
    private sealed record Witness(WorkerAssignment Assignment, MediaPrompt[] Prompts, int[][] Ids, BatchToken[] Expected);

    internal static async Task RunAsync(string folder, CancellationToken ct)
    {
        foreach (var name in new[] { "plain", "packed", "gated", "bf16" })
        {
            string model = Path.Combine(folder, name);
            await ReplayAsync(model, model, false, ct);
        }
    }

    internal static async Task ReplayAsync(string model, string folder, bool planned, CancellationToken ct)
    {
        var witness = JsonSerializer.Deserialize<Witness>(File.ReadAllBytes(Path.Combine(folder, "media.json")))!;
        var options = DecoderStorageFixture.Settings(witness.Assignment.Job.Workload);
        await using var server = await StartAsync(folder, witness, ct);
        var address = new Uri(server.Urls.Single());
        using var storage = new ProviderConnection(new("local", address), options);
        if (!planned) await RejectInvalidAsync(storage, folder, witness, ct);
        await CheckAsync(storage, model, witness, options, address, planned, ct);
    }

    private static async Task<WebApplication> StartAsync(string model, Witness witness, CancellationToken ct)
    {
        var server = DecoderStorageFixture.CreateServer();
        for (int row = 0; row < witness.Prompts.Length; row++)
        for (int part = 0; part < witness.Prompts[row].Files.Length; part++)
        {
            string name = MediaInput.FileName(row, part);
            string path = Path.GetFullPath(Path.Combine(model, name));
            server.MapGet("/devstoreaccount1/fixtures/" + name, () => Results.File(path));
        }
        await server.StartAsync(ct);
        return server;
    }

    private static async Task CheckAsync(ProviderConnection storage, string model, Witness witness, ComputeOptions options,
        Uri address, bool planned, CancellationToken ct)
    {
        var assignment = witness.Assignment;
        var job = assignment.Job;
        var source = new SafeTensorArchive(model);
        var sessions = new List<DecoderSession>();
        var paths = new List<string>();
        var watch = Stopwatch.StartNew();
        string[]? text = null;
        bool owned = false;
        try
        {
            for (int i = 0; i < job.Layers.Length; i++)
            {
                var stage = (assignment with { Index = i }).Definition;
                var limits = options;
                if (planned)
                {
                    limits = DecoderStorageFixture.Settings(stage.Workload);
                    limits.MemoryCeilingMiB = checked((int)((stage.PeakBytes + 1048575) >> 20));
                    limits.Validate();
                }
                var session = await DecoderSession.StartAsync(limits, stage, async (path, token) =>
                {
                    paths.Add(path);
                    MediaInput[]? media = null;
                    if (stage.First)
                    {
                        await using var control = new Control(witness.Prompts, address, path);
                        (text, media) = await storage.LoadMediaAsync(control, assignment, path, token);
                        if (!control.Finished) throw new InvalidDataException("Missing activation request.");
                    }
                    await SafeTensorArchive.StageAsync(source, stage, path, token);
                    return new(stage.First ? model : null, media);
                }, ct);
                sessions.Add(session);
                if (!stage.First && (session.Tokenizer != null || Directory.EnumerateFiles(paths[^1], "*.activation").Any() ||
                    File.Exists(Path.Combine(paths[^1], "tokenizer.json"))))
                    throw new InvalidDataException("A peer received private inputs.");
            }
            if (sessions.Count < 2 || sessions.Select(s => s.ProcessId).Distinct().Count() != sessions.Count || text == null)
                throw new InvalidDataException("Expected independent processes for each stage.");
            var tokenizer = sessions[0].Tokenizer!;
            var ids = text.Select(tokenizer.Encode).ToArray();
            if (ids.Length != witness.Ids.Length || ids.Where((x, i) => !x.SequenceEqual(witness.Ids[i])).Any())
                throw new InvalidDataException("Wrong isolated media prompt.");
            await using var pipeline = new DecoderPipeline(sessions.Select(s => s.OwnedStage()).ToArray());
            owned = true;
            int index = 0;
            double error = 0;
            double setup = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            await foreach (var item in pipeline.GenerateBatchAsync(ids, job.MaxNewTokens, ct))
            {
                var expected = witness.Expected[index++];
                if (item.Sequence != expected.Sequence || item.Position != expected.Position ||
                    item.Final != expected.Final || item.Token.Id != expected.Token.Id)
                    throw new InvalidDataException("Changed isolated token sequence.");
                error = Math.Max(error, Math.Abs(item.Token.Score - expected.Token.Score));
                if (item.Final) _ = tokenizer.Decode([item.Token.Id]);
            }
            if (index != witness.Expected.Length || !(error <= 1e-4))
                throw new InvalidDataException("Isolated output differs from dense inference.");
            Console.WriteLine($"PASS {Path.GetFileName(model)} {ids.Length} entries, {index} tokens, error {error:E3}, " +
                $"startup {setup:F0} ms, decode {watch.Elapsed.TotalMilliseconds:F0} ms, " +
                $"peak {string.Join("/", sessions.Select(x => x.PeakBytes >> 20))} MiB, " +
                $"planned {string.Join("/", sessions.Select(x => (x.Stage.Definition.PeakBytes + 1048575) >> 20))} MiB");
        }
        finally
        {
            if (!owned) foreach (var session in sessions) await session.DisposeAsync();
        }
        if (paths.Any(Directory.Exists)) throw new InvalidDataException("Private media profile was retained.");
    }

    private static async Task RejectInvalidAsync(ProviderConnection storage, string model, Witness witness, CancellationToken ct)
    {
        var assignment = witness.Assignment;
        await using var control = new Control(witness.Prompts, new Uri("http://127.0.0.1:1/"), model, invalid: true);
        try
        {
            await storage.LoadMediaAsync(control, assignment, model, ct);
            throw new InvalidOperationException("Accepted an untrusted artifact location.");
        }
        catch (InvalidDataException) { }
        var file = witness.Prompts[0].Files[0];
        var bytes = File.ReadAllBytes(Path.Combine(model, MediaInput.FileName(0, 0)));
        foreach (var failure in new[] { "length", "short", "long", "hash", "redirect", "range", "encoding" })
        {
            using var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(failure switch
                {
                    "short" => bytes[..^1], "long" => [.. bytes, 0], _ => bytes
                })
            };
            response.Content.Headers.ContentLength = failure == "length" ? file.Bytes + 1 : file.Bytes;
            if (failure == "redirect") response.StatusCode = HttpStatusCode.Redirect;
            if (failure == "encoding") response.Content.Headers.ContentEncoding.Add("gzip");
            if (failure == "range") response.StatusCode = HttpStatusCode.PartialContent;
            var descriptor = failure == "hash" ? file with { Sha256 = new string('0', 64) } : file;
            try
            {
                await ProviderConnection.CopyMediaAsync(descriptor, response, Stream.Null, new byte[17], ct);
                throw new InvalidOperationException("Accepted invalid response " + failure);
            }
            catch (InvalidDataException) { }
        }
    }

    private sealed class Control(MediaPrompt[] prompts, Uri address, string directory, bool invalid = false) : IMessageChannel
    {
        private int _index;
        private bool _pending;
        public long SentBytes => 0;
        public long ReceivedBytes => 0;
        internal bool Finished => !_pending && _index == prompts.Length;

        public ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            if (_pending || _index >= prompts.Length || !bytes.IsEmpty || kind != MessageKind.GetMedia)
                throw new InvalidOperationException("Unexpected control request.");
            if (_index > 0)
                for (int part = 0; part < prompts[_index - 1].Files.Length; part++)
                    if (!File.Exists(Path.Combine(directory, MediaInput.FileName(_index - 1, part))))
                        throw new InvalidOperationException("Premature media request.");
            _pending = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
        {
            if (!_pending) throw new InvalidOperationException("Unrequested media.");
            _pending = false;
            var input = prompts[_index];
            string prefix = invalid ? "/untrusted/" : "/devstoreaccount1/fixtures/";
            var files = input.Files.Select((file, part) => file with
            {
                Url = new Uri(address, prefix + MediaInput.FileName(_index, part) + "?sig=test").AbsoluteUri
            }).ToArray();
            _index++;
            var body = JsonSerializer.SerializeToUtf8Bytes(input with { Files = files }, JsonSerializerOptions.Web);
            if (body.Length > maxBytes) throw new InvalidDataException("Media control frame overflow.");
            return ValueTask.FromResult(new Message(MessageKind.Media, body));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
