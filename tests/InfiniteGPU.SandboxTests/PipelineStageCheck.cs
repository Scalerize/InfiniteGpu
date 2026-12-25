using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;

internal static class PipelineStageCheck
{
    internal readonly record struct Measurement(double ComputeSeconds, double TotalSeconds, long PeakBytes);

    internal static async Task<Measurement> RunAsync(string checkpoint, string fixture, long limitMiB,
        TimeSpan? timeoutOverride = null)
    {
        using var timeout = new CancellationTokenSource(timeoutOverride ?? TimeSpan.FromMinutes(8));
        var ct = timeout.Token;
        long start = Stopwatch.GetTimestamp();
        using var worker = AppContainerWorker.StartPipeline(checked(limitMiB * 1048576));
        var errors = new StreamReader(worker.Error).ReadToEndAsync(ct);
        var destination = Directory.CreateDirectory(Path.Combine(worker.TempDirectory, "model"));
        foreach (var file in new DirectoryInfo(checkpoint).EnumerateFiles())
        {
            if (file.Extension is not (".safetensors" or ".json" or ".txt" or ".jinja" or ".model") ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Unexpected file in test bundle.");
            file.CopyTo(Path.Combine(destination.FullName, file.Name));
        }
        foreach (var file in new DirectoryInfo(fixture).EnumerateFiles("input.*"))
        {
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                file.Name is not ("input.audio" or "input.image" or "input.video" or "input.activation") &&
                (file.Name.Split('.') is not ["input", var index, "activation"] || !int.TryParse(index, out int i) || i < 0))
                throw new InvalidDataException("Unexpected file in test inputs.");
            file.CopyTo(Path.Combine(worker.TempDirectory, file.Name));
        }
        var request = await File.ReadAllTextAsync(Path.Combine(fixture, "request.json"), ct);
        using var payload = JsonDocument.Parse(request);
        await worker.Input.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload.RootElement) + "\n"), ct);
        await worker.Input.FlushAsync(ct);
        var response = await new StreamReader(worker.Output).ReadLineAsync(ct);
        await worker.Process.WaitForExitAsync(ct);
        if (response == null || worker.Process.ExitCode != 0)
            throw new InvalidOperationException($"Worker exit {worker.Process.ExitCode:X8}, peak " +
                $"{worker.PeakBytes / 1048576d:F1} MiB. {response} {await errors}");
        using var result = JsonDocument.Parse(response);
        if (!result.RootElement.GetProperty("ok").GetBoolean()) throw new InvalidDataException("The stage failed.");
        string comparison;
        string? binary = new[] { "ply", "json", "pcm", "mp4", "png" }
            .SingleOrDefault(key => File.Exists(Path.Combine(fixture, $"expected.{key}.sha256")));
        if (binary != null)
        {
            string expectedFormat = binary == "pcm" ? "wav" : binary;
            string name = $"expected.{binary}.sha256";
            var digest = await File.ReadAllBytesAsync(Path.Combine(fixture, name), ct);
            using var output = File.OpenRead(Path.Combine(worker.TempDirectory, "result.bin"));
            var actual = SHA256.HashData(output);
            if (result.RootElement.GetProperty("format").GetString() != expectedFormat || output.Length <= 44 ||
                !actual.AsSpan().SequenceEqual(digest))
            {
                Console.WriteLine($"Mismatch {expectedFormat}, digest {Convert.ToHexString(actual)}, " +
                    $"compute {result.RootElement.GetProperty("seconds").GetDouble():F3}s, peak commit {worker.PeakBytes / 1048576d:F1} MiB.");
                if (binary == "ply") Console.WriteLine(PlyDifference.Describe(fixture, digest, output));
                throw new InvalidDataException("Local and isolated binary outputs differ.");
            }
            comparison = $"{output.Length} identical {expectedFormat.ToUpperInvariant()} bytes";
        }
        else if (File.Exists(Path.Combine(fixture, "expected.activation")) || File.Exists(Path.Combine(fixture, "expected.0.activation")))
        {
            if (result.RootElement.GetProperty("format").GetString() != "igpa")
                throw new InvalidDataException("The stage did not return an activation.");
            int count = Directory.GetFiles(fixture, "expected.*.activation").Length;
            if (count > 0 && result.RootElement.GetProperty("windows").GetInt32() != count)
                throw new InvalidDataException("The number of activation branches differs.");
            long total = 0;
            for (int i = 0; i < Math.Max(1, count); ++i)
            {
                string part = count == 0 ? "" : $".{i}";
                using var reference = File.OpenRead(Path.Combine(fixture, $"expected{part}.activation"));
                using var output = File.OpenRead(Path.Combine(worker.TempDirectory, $"result{part}.bin"));
                if (!SHA256.HashData(reference).AsSpan().SequenceEqual(SHA256.HashData(output)))
                    throw new InvalidDataException("Local reference and isolated stage activations differ.");
                total += output.Length;
            }
            comparison = $"{total} identical activation bytes";
        }
        else
        {
            using var expected = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture, "expected.json"), ct));
            string key = expected.RootElement.GetProperty("json").ValueKind == JsonValueKind.Null ? "text" : "json";
            if (key == "json" && result.RootElement.TryGetProperty("format", out var format) && format.GetString() == "json")
            {
                // Reuse pre-streaming fixtures to prove the public payload is byte-for-byte unchanged.
                var previous = Encoding.UTF8.GetBytes(expected.RootElement.GetProperty(key).GetRawText());
                using var output = File.OpenRead(Path.Combine(worker.TempDirectory, "result.bin"));
                if (!SHA256.HashData(output).AsSpan().SequenceEqual(SHA256.HashData(previous)))
                    throw new InvalidDataException("A streamed result changed its numeric payload.");
            }
            else if (!JsonElement.DeepEquals(expected.RootElement.GetProperty(key), result.RootElement.GetProperty(key)))
                throw new InvalidDataException("Local and isolated model results differ.");
            comparison = $"identical {key} result";
        }
        var measurement = new Measurement(result.RootElement.GetProperty("seconds").GetDouble(),
            Stopwatch.GetElapsedTime(start).TotalSeconds, worker.PeakBytes);
        Console.WriteLine($"PASS AppContainer stage, {comparison}, compute {measurement.ComputeSeconds:F3}s, " +
            $"total {measurement.TotalSeconds:F3}s, peak commit {measurement.PeakBytes / 1048576d:F1} MiB under {limitMiB} MiB.");
        return measurement;
    }
}
