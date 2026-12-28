using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;

internal static class CaptureCheck
{
    internal static async Task RunAsync(string fixture)
    {
        string source = Path.GetFullPath(fixture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var elapsed = Stopwatch.StartNew();
        using var request = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "request.json")));
        var response = Path.Combine(source, "reply.json");
        if (File.Exists(response))
        {
            using var expected = JsonDocument.Parse(File.ReadAllBytes(response));
            if (expected.RootElement.TryGetProperty("code", out var code) &&
                code.GetString() == "task_selection_required")
            {
                var wanted = expected.RootElement.GetProperty("choices")
                    .Deserialize<CaptureChoice[]>(JsonSerializerOptions.Web)!;
                try
                {
                    await CaptureWorker.RunAsync(destination => Prepare(source, destination), 128 << 20, deadline.Token);
                    throw new InvalidOperationException("The graph requires explicit confirmation of its class.");
                }
                catch (CaptureSelectionException selection) when (selection.Choices.SequenceEqual(wanted))
                {
                    Console.WriteLine($"PASS {wanted.Length} explicit library choices after {elapsed.Elapsed.TotalSeconds:F2}s.");
                    return;
                }
            }
        }
        if (request.RootElement.TryGetProperty("source", out var description) &&
            description.TryGetProperty("processor", out var processor))
        {
            bool media = processor.TryGetProperty("image", out _) || processor.TryGetProperty("audio", out _);
            var program = await CaptureWorker.RunAsync(destination => Prepare(source, destination),
                128 << 20, deadline.Token, media: media);
            VerifyProcessor(program, source, media);
            Console.WriteLine($"Captured {program.Graph.Length} graph bytes with verified private inputs after {elapsed.Elapsed.TotalSeconds:F2}s.");
            if (processor.TryGetProperty("generation", out _))
                await VerifyDecoderAsync(source, program.Manifest, program.Processor!.Value, elapsed);
            return;
        }
        if (request.RootElement.TryGetProperty("training", out _))
        {
            var program = await CaptureWorker.RunAsync(destination => Prepare(source, destination),
                128 << 20, deadline.Token, training: true);
            var files = VerifyTraining(program);
            Console.WriteLine($"Captured {files.Training.Length} + {files.Optimizer.Length} + {files.Checkpoint.Length} SGD bytes after {elapsed.Elapsed.TotalSeconds:F2}s.");
            return;
        }
        string profile, image;
        using (var worker = AppContainerWorker.StartCapture(4L << 30, destination => Prepare(source, destination), deadline.Token))
        {
            profile = worker.ProfileDirectory;
            image = worker.ImageDirectory;
            Console.WriteLine($"Verified AppContainer starting after {elapsed.Elapsed.TotalSeconds:F2}s.");
            var stdout = new StreamReader(worker.Output).ReadToEndAsync(deadline.Token);
            var stderr = new StreamReader(worker.Error).ReadToEndAsync(deadline.Token);
            await worker.Process.WaitForExitAsync(deadline.Token);
            string result = await stdout, messages = await stderr;
            if (worker.Process.ExitCode != 0)
                throw new InvalidOperationException($"Capture failed ({worker.Process.ExitCode:X8}) {result[..Math.Min(result.Length, 200)]} {messages[..Math.Min(messages.Length, 900)]}");
            using var reply = JsonDocument.Parse(result);
            if (!reply.RootElement.GetProperty("ok").GetBoolean()) throw new InvalidDataException("No graph.");
            var output = Path.Combine(worker.TempDirectory, "out");
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "manifest.json")));
            var bytes = File.ReadAllBytes(Path.Combine(output, "model.onnx"));
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != manifest.RootElement.GetProperty("graph").GetProperty("sha256").GetString())
                throw new InvalidDataException("Captured graph digest mismatch.");
            string reference = Path.Combine(source, "out", "manifest.json");
            if (File.Exists(reference))
            {
                using var expected = JsonDocument.Parse(File.ReadAllBytes(reference));
                var origin = expected.RootElement.GetProperty("source");
                if (origin.TryGetProperty("resolution", out _) &&
                    !JsonElement.DeepEquals(origin, manifest.RootElement.GetProperty("source")))
                    throw new InvalidDataException("Selected library class disagrees with the reference.");
            }
            Console.WriteLine($"Captured {bytes.Length} bytes after {elapsed.Elapsed.TotalSeconds:F2}s. Peak {worker.PeakBytes:N0} B.");
        }
        if (Directory.Exists(profile) || Directory.Exists(image) && !WorkerImage.IsInstalled(image))
            throw new IOException("Left a capture directory behind.");
    }

    internal static CapturedFiles VerifyTraining(CapturedProgram program)
    {
        var files = program.Files ?? throw new InvalidDataException("Missing training artifacts.");
        using var proof = JsonDocument.Parse(program.Manifest);
        var training = proof.RootElement.GetProperty("trainingArtifacts");
        foreach (var (key, bytes) in new[] { ("training", files.Training), ("optimizer", files.Optimizer),
                     ("checkpoint", files.Checkpoint) })
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != training.GetProperty(key).GetProperty("sha256").GetString())
                throw new InvalidDataException("Training capture failed verification.");
        return files;
    }

    private static void VerifyProcessor(CapturedProgram program, string root, bool media)
    {
        using var expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "reply.json")));
        using var manifest = JsonDocument.Parse(program.Manifest);
        var graph = manifest.RootElement.GetProperty("graph").GetProperty("sha256").GetString();
        if (Convert.ToHexStringLower(SHA256.HashData(program.Graph)) != graph ||
            program.Processor is not { } report ||
            !JsonElement.DeepEquals(expected.RootElement.GetProperty("processor"), report))
            throw new InvalidDataException("The graph or private input report differs from the reference.");
        var files = program.PrivateTensors ?? [];
        int count = media ? report.GetProperty("tensors").EnumerateObject().Count() : 0;
        if (count != files.Length || media && count == 0) throw new InvalidDataException("Unexpected file count.");
        for (int i = 0; i < files.Length; i++)
        {
            var tensor = File.ReadAllBytes(Path.Combine(root, "out", $"processor{i:000}.bin"));
            if (!files[i].AsSpan().SequenceEqual(tensor)) throw new InvalidDataException("Preprocessing parity failed.");
        }
    }

    internal static async Task VerifyVocabulariesAsync(string root)
    {
        foreach (string model in new[] { "causal", "seq2seq", "image", "audio" })
        {
            string source = Path.Combine(Path.GetFullPath(root), "generation-" + model);
            using var report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "reply.json")));
            await VerifyDecoderAsync(source, File.ReadAllBytes(Path.Combine(source, "out", "manifest.json")),
                report.RootElement.GetProperty("processor"), Stopwatch.StartNew(), tamper: model == "causal");
        }
        Console.WriteLine("PASS isolated C# decoder with four pinned vocabularies, cancellation and rejected tampering.");
    }

    private static async Task VerifyDecoderAsync(string source, byte[] proof, JsonElement processor, Stopwatch elapsed,
        bool tamper = false)
    {
        using var oracle = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "expected.json")));
        using var expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "expected-text.json")));
        using var manifest = JsonDocument.Parse(proof);
        var generation = manifest.RootElement.GetProperty("capture").GetProperty("generation");
        using var decoder = generation.TryGetProperty("encoderInput", out _)
            ? JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "decoder.json"))) : null;
        var report = decoder?.RootElement ?? processor;
        if (decoder != null && report.GetProperty("className").GetString() != generation.GetProperty("tokenizerClass").GetString())
            throw new InvalidDataException("A different tokenizer was captured.");
        var count = oracle.RootElement.GetProperty("generated_length").GetProperty("values")[0].GetInt32();
        var ids = oracle.RootElement.GetProperty("generated_ids").GetProperty("values")[0].EnumerateArray()
            .Take(count).Select(i => i.GetInt32()).ToArray();
        var config = File.ReadAllBytes(Path.Combine(source, "snapshot", "config.json"));
        var reference = new TokenDecoder(report.GetProperty("className").GetString()!,
            report.GetProperty("sha256").GetString()!, Convert.ToHexStringLower(SHA256.HashData(config)),
            generation.GetProperty("vocabSize").GetInt32(), generation.GetProperty("maxNewTokens").GetInt32());
        var files = Directory.EnumerateFiles(Path.Combine(source, "processor"))
            .Where(file => ProcessorSnapshot.Accepts(Path.GetFileName(file), InputProcessor.Text))
            .ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes, StringComparer.Ordinal);
        var vocabulary = new TextDecoding(reference, new ProcessorSnapshot(files, InputProcessor.Text), config);
        var before = elapsed.Elapsed;
        if (tamper)
        {
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            try
            {
                await VocabularyWorker.DecodeAsync(_ => throw new InvalidOperationException("Staged after cancellation."),
                    stopped.Token);
                throw new InvalidOperationException("Expected cancellation.");
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            try
            {
                await VocabularyWorker.DecodeAsync(folder =>
                {
                    vocabulary.Write(folder, ids, default);
                    File.AppendAllText(Path.Combine(folder, "processor", "tokenizer.json"), " ");
                }, default);
                throw new InvalidOperationException("Accepted changed vocabulary bytes.");
            }
            catch (InvalidDataException) { }
        }
        var text = await VocabularyWorker.DecodeAsync(folder => vocabulary.Write(folder, ids, default), default);
        if (text != expected.RootElement.GetProperty("text").GetString())
            throw new InvalidDataException("Text decoding differs from the original vocabulary.");
        Console.WriteLine($"Decoded {ids.Length} token IDs without model weights in {(elapsed.Elapsed - before).TotalSeconds:F2}s.");
    }

    private static void Prepare(string source, string destination)
    {
        foreach (var name in new[] { "request.json", "model.onnx", "image.bin", "audio.wav" })
            if (File.Exists(Path.Combine(source, name)))
                File.Copy(Path.Combine(source, name), Path.Combine(destination, name));
        var files = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var child in new[] { "snapshot", "adapter-00000", "processor" })
        {
            string input = Path.Combine(source, child);
            if (!Directory.Exists(input)) continue;
            foreach (var file in Directory.EnumerateFiles(input, "*", files))
            {
                string path = Path.Combine(destination, child, Path.GetRelativePath(input, file));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(file, path);
            }
        }
    }
}
