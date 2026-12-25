using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static class FeatureMatrixOutputChecks
{
    // Dense numerical tests intentionally read the small reference matrix into memory.
    // Production verifies and uploads the file incrementally.
    internal static PipelineReply Inline(PipelineReply reply, string directory)
    {
        if (reply.Format != "json") return reply;
        if (reply.Json != null) throw new InvalidDataException("Duplicate feature response.");
        var data = File.ReadAllBytes(Path.Combine(directory, "result.bin"));
        return reply with { Format = null, Json = JsonElement.Parse(data) };
    }

    internal static async Task RunAsync(CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-FeatureOutput-");
        try
        {
            string path = Path.Combine(temp.FullName, "result.bin");
            const int width = 113, count = 1027;
            var random = new Random(582);
            float[][] rows = Enumerable.Range(0, count).Select(i => Enumerable.Range(0, width)
                .Select(j => j == 0 ? float.Epsilon : random.NextSingle() - .5f).ToArray()).ToArray();
            byte[] baseline = JsonSerializer.SerializeToUtf8Bytes(rows);
            using (var inline = new FeatureMatrixOutput(path, width, baseline.Length, ct))
            {
                inline.Add(rows[0]);
                var reply = inline.Complete();
                if (reply.Json?.GetRawText() != JsonSerializer.Serialize(rows[..1]) || File.Exists(path))
                    throw new InvalidDataException("A short feature response changed.");
            }
            using (var spool = new FeatureMatrixOutput(path, width, baseline.Length, ct))
            {
                foreach (var row in rows) spool.Add(row);
                if (spool.Complete() is not { Format: "json", Json: null })
                    throw new InvalidDataException("A long feature response was kept in memory.");
            }
            await using (var file = File.OpenRead(path))
            {
                var info = await FeatureMatrixFile.InspectAsync(file, baseline.Length, ct);
                if (info != new FeatureMatrixFile(count, width, baseline.Length, Convert.ToHexString(SHA256.HashData(baseline))))
                    throw new InvalidDataException("Feature file differs from inline JSON.");
                using var parts = new Fragmented(baseline);
                if (await FeatureMatrixFile.InspectAsync(parts, baseline.Length, ct) != info)
                    throw new InvalidDataException("Small reads changed a feature file.");
            }

            using (var scope = NewDisposeScope())
            {
                var batch = tensor(rows.SelectMany(r => r).ToArray()).view(1, count, width);
                var strided = batch.transpose(1, 2).contiguous().transpose(1, 2);
                using var spool = new FeatureMatrixOutput(path, width, baseline.Length, ct);
                SpeechEncoderChecks.Reject(() => spool.Add(strided.transpose(1, 2)));
                SpeechEncoderChecks.Reject(() => spool.Add(strided.expand(2, count, width)));
                spool.Add(strided);
                if (spool.Complete() is not { Format: "json", Json: null })
                    throw new InvalidDataException("A large strided tensor was kept in memory.");
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(baseline))
                throw new InvalidDataException("A strided tensor changed the feature response.");
            SpeechEncoderChecks.Reject(() =>
            {
                using var spool = new FeatureMatrixOutput(path, width, baseline.Length - 1, ct);
                foreach (var row in rows) spool.Add(row);
                spool.Complete();
            });
            if (File.Exists(path)) throw new InvalidDataException("A rejected file remained on disk.");

            using var cancel = new CancellationTokenSource();
            try
            {
                using var spool = new FeatureMatrixOutput(path, width, baseline.Length, cancel.Token);
                foreach (var row in rows) spool.Add(row);
                cancel.Cancel();
                spool.Complete();
                throw new InvalidDataException("Ignored output cancellation.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            if (File.Exists(path)) throw new InvalidDataException("A cancelled file remained on disk.");
            using var interrupted = new CancellationTokenSource();
            using var shortRead = new Fragmented(baseline, interrupted);
            try
            {
                await FeatureMatrixFile.InspectAsync(shortRead, baseline.Length, interrupted.Token);
                throw new InvalidDataException("Ignored verification cancellation.");
            }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { }

            await Reject(baseline, baseline.Length - 1);
            foreach (string value in new[] { "[]", "[1]", "[[]]", "[[1],[2,3]]", "[[0,", "[[1e50]]", "[[null]]", "[[2]][]" })
                await Reject(Encoding.UTF8.GetBytes(value), 1024);
            Console.WriteLine($"PASS streamed {baseline.Length} exact JSON bytes, fragmented reads, limits, cancellation and SHA-256");
        }
        finally { temp.Delete(true); }

        async Task Reject(byte[] bytes, int limit)
        {
            using var source = new MemoryStream(bytes);
            try { await FeatureMatrixFile.InspectAsync(source, limit, ct); }
            catch (Exception e) when (e is InvalidDataException or JsonException) { return; }
            throw new InvalidOperationException("Accepted invalid feature output.");
        }
    }

    private sealed class Fragmented(byte[] values, CancellationTokenSource? interruption = null) : MemoryStream(values)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var result = base.ReadAsync(buffer[..Math.Min(buffer.Length, 137)], ct);
            interruption?.Cancel();
            return result;
        }
    }
}
