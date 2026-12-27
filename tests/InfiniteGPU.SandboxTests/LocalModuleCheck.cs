using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;

internal static class LocalModuleCheck
{
    internal static async Task RunAsync(string folder, string sha256, string operation)
    {
        if (operation is not ("export" or "run" or "train")) throw new ArgumentException("Expected export, train or run.");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = limit.Token;
        await CheckLinksAsync(token);
        var approval = new LocalModuleApproval(Convert.FromHexString(sha256), operation == "run");
        string source = Path.GetFullPath(folder);
        var selected = new Dictionary<string, byte[]>();
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name is not ("model.py" or "request.json" or "state.safetensors") &&
                !name.EndsWith(".npy", StringComparison.Ordinal)) continue;
            selected.Add(name, await CaptureFiles.ReadAsync(file, 8 << 20, token));
        }
        if (Digest(selected["model.py"]) != approval.SourceSha256) throw new InvalidDataException("Review this fixture.");
        if (operation == "train")
        {
            var program = await CaptureWorker.RunAsync(Stage, 128 << 20, token, training: true, approval);
            var files = CaptureCheck.VerifyTraining(program);
            using var proof = JsonDocument.Parse(program.Manifest);
            var root = proof.RootElement;
            if (root.GetProperty("source").GetProperty("sha256").GetString() != approval.SourceSha256 ||
                root.GetProperty("requestSha256").GetString() != Digest(selected["request.json"]) ||
                root.GetProperty("graph").GetProperty("sha256").GetString() != Digest(program.Graph))
                throw new InvalidDataException("Wrong local training module.");
            Console.WriteLine($"PASS isolated SGD module, {program.Graph.Length} graph bytes, " +
                $"{files.Training.Length + files.Optimizer.Length + files.Checkpoint.Length} training bytes.");
            return;
        }
        var length = await CaptureWorker.RunLocalAsync(Stage, approval, Inspect, token);
        Console.WriteLine($"PASS isolated local module, {operation}, {length} verified bytes and hard-link rejection.");

        void Stage(string directory)
        {
            foreach (var (name, bytes) in selected) File.WriteAllBytes(Path.Combine(directory, name), bytes);
        }

        async Task<long> Inspect(string directory, CancellationToken ct)
        {
            var raw = await CaptureFiles.ReadAsync(Path.Combine(directory, "manifest.json"), 4 << 20, ct);
            using var manifest = JsonDocument.Parse(raw);
            var root = manifest.RootElement;
            if (root.GetProperty("requestSha256").GetString() != Digest(selected["request.json"]) ||
                root.GetProperty("source").GetProperty("sha256").GetString() != approval.SourceSha256 ||
                root.GetProperty("runtime").GetString() != (approval.Dynamic ? "python" : "onnx"))
                throw new InvalidDataException("Fixture provenance mismatch.");
            long total = 0;
            if (approval.Dynamic)
            {
                var capture = root.GetProperty("capture");
                var segments = capture.GetProperty("segments");
                if (capture.GetProperty("method").GetString() != "dynamo" ||
                    segments.EnumerateArray().Any(segment =>
                        segment.GetProperty("reuse").GetString() != "this-invocation-only"))
                    throw new InvalidDataException("A dynamic segment was marked reusable.");
                var remaining = Directory.EnumerateFiles(Path.Combine(source, "expected"), "*.npy")
                    .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal);
                int i = 0;
                foreach (var item in root.GetProperty("outputs").EnumerateArray())
                {
                    var bytes = await CaptureFiles.ReadAsync(Path.Combine(directory, $"output{i++:D3}.npy"), 8 << 20, ct);
                    if (item.GetProperty("sha256").GetString() != Digest(bytes))
                        throw new InvalidDataException("Invalid array digest.");
                    string key = item.GetProperty("name").GetString()!;
                    if (!key.All(char.IsAsciiLetterOrDigit) || key.Length == 0 || !remaining.Remove(key))
                        throw new InvalidDataException("Unexpected or duplicate output.");
                    var expected = await CaptureFiles.ReadAsync(Path.Combine(source, "expected", key + ".npy"), 8 << 20, ct);
                    if (!bytes.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("Unexpected calculation.");
                    total += bytes.Length;
                }
                if (remaining.Count != 0) throw new InvalidDataException("Missing dynamic output.");
                Console.WriteLine($"PASS {i} exact arrays and {segments.GetArrayLength()} invocation-only segments.");
            }
            else
            {
                var bytes = await CaptureFiles.ReadAsync(Path.Combine(directory, "model.onnx"), 8 << 20, ct);
                if (root.GetProperty("graph").GetProperty("sha256").GetString() != Digest(bytes))
                    throw new InvalidDataException("Invalid graph digest.");
                await CheckExportEvidence(source, root, ct);
                total = bytes.Length;
            }
            if (total == 0) throw new InvalidDataException("Missing results.");
            return total;
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task CheckExportEvidence(string directory, JsonElement actual, CancellationToken token)
    {
        string reference = Path.Combine(directory, "out", "manifest.json");
        if (!File.Exists(reference)) return;
        using var expected = JsonDocument.Parse(await CaptureFiles.ReadAsync(reference, 4 << 20, token));
        if (!expected.RootElement.TryGetProperty("capture", out var capture)) return;
        foreach (var key in new[] { "guards", "decomposition" })
        {
            if (!capture.TryGetProperty(key, out var item)) continue;
            if (!JsonElement.DeepEquals(item, actual.GetProperty("capture").GetProperty(key)))
                throw new InvalidDataException("The private export disagrees with the verified capture.");
            Console.WriteLine($"PASS isolated {key} evidence matched the reference.");
        }
    }

    private static async Task CheckLinksAsync(CancellationToken ct)
    {
        using var temp = new TemporaryFiles();
        var original = Path.Combine(temp.DirectoryPath, "data.bin");
        var link = Path.Combine(temp.DirectoryPath, "linked.bin");
        await File.WriteAllBytesAsync(original, [1, 2, 3], ct);
        if (!CreateHardLinkW(link, original, IntPtr.Zero)) throw new IOException("Cannot create the hard-link fixture.");
        try { await CaptureFiles.ReadAsync(link, 1024, ct); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("A linked file was accepted.");
    }

    private sealed class TemporaryFiles : IDisposable
    {
        internal string DirectoryPath { get; } = Directory.CreateTempSubdirectory("local-module-").FullName;
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string file, string existing, IntPtr security);
}
