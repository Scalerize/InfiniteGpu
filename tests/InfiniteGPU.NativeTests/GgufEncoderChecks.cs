using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

/// <summary>Compare the real quantized archive and an independently unpacked dense checkpoint.
/// The two models share the same metadata and WordPiece vocabulary, with disjoint weight files.</summary>
internal static class GgufEncoderChecks
{
    internal static async Task VerifyAsync(string source, CancellationToken ct)
    {
        using var hub = new HubClient(new RepositoryFixture(source));
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct), new(), ct);
        if (catalog.Network is not { Family: PipelineFamily.Encoder } network || catalog.Layout == null)
            throw new InvalidDataException("A text encoder is required.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-GGUF-Encoder-");
        try
        {
            string compact = temp.CreateSubdirectory("compact").FullName;
            string dense = temp.CreateSubdirectory("dense").FullName;
            await hub.MaterializeAsync(catalog, new(0, network.Blocks), new(), compact, ct);
            var archive = new SafeTensorArchive(compact);
            Expand(archive, compact, dense);

            var plan = new DevicePlanner(catalog.Layout, 1, new long[network.Blocks], [], 0, 0)
                .Plan(0, 3, 3, 2);
            var visited = new HashSet<string>();
            foreach (var item in plan)
            {
                var stage = item.Stage;
                string path = temp.CreateSubdirectory($"stage-{stage.Range.Start}").FullName;
                long bytes = await hub.MaterializeAsync(catalog, stage.Range, new(), path, ct);
                var part = new SafeTensorArchive(path);
                if (part.Tensors.Count == 0 || bytes > stage.DownloadBytes) throw new InvalidDataException("Missing weights or exceeded stage budget.");
                foreach (var tensor in part.Tensors)
                {
                    var full = archive.Resolve(tensor.Name);
                    if (!visited.Add(tensor.Name) || !network.Includes(tensor.Name, stage.Range) ||
                        tensor.Ggml != full.Ggml || !RepositoryFixture.ReadDigest(tensor).SequenceEqual(RepositoryFixture.ReadDigest(full)))
                        throw new InvalidDataException("A stage received a duplicated, unrelated or changed tensor.");
                }
            }
            if (visited.Count != archive.Tensors.Count) throw new InvalidDataException("Missing partial tensors.");
            Console.WriteLine($"PASS {visited.Count} distinct tensors, {plan.Length} HTTP range stages.");

            const string text = "The train to Paris leaves at eight.";
            foreach (var other in new[] { "At eight o'clock the train departs for Paris.", "A small dog runs across the grass." })
                Compare("sentence-similarity", JsonSerializer.Serialize(new { text, other }));
            if (catalog.Program!.Supports("feature-extraction"))
                Compare("feature-extraction", JsonSerializer.Serialize(new { text }));

            void Compare(string task, string input)
            {
                double[] packed = Run(compact, 3), expanded = Run(dense, 1);
                if (packed.Length == 0 || packed.Length != expanded.Length) throw new InvalidDataException("Output shape differs.");
                double error = packed.Zip(expanded, (a, b) => Math.Abs(a - b)).Max();
                if (!(error <= 5e-5)) throw new InvalidDataException($"Dense reference mismatch: {error:E5}");
                Console.WriteLine($"PASS dense reference, {packed.Length} numbers, maximum absolute error {error:E5}.");

                double[] Run(string root, int stages)
                {
                    string[] options = stages == 1 ? ["1", "1"] : ["--tile", "3", stages.ToString(), "1"];
                    using var output = JsonDocument.Parse(ModelChecks.Run(root, task, input, options));
                    var result = output.RootElement;
                    return result.ValueKind == JsonValueKind.Array ? result.EnumerateArray().Select(p => p.GetDouble()).ToArray()
                        : [result.GetProperty("score").GetDouble()];
                }
            }
        }
        finally { temp.Delete(true); }
    }

    private static void Expand(SafeTensorArchive archive, string source, string destination)
    {
        foreach (var name in new[] { "config.json", "tokenizer.json" })
            File.Copy(Path.Combine(source, name), Path.Combine(destination, name));
        var weights = archive.Tensors.OrderBy(t => t.Offset).ToArray();
        using var output = File.Create(Path.Combine(destination, "model.safetensors"));
        output.Write(HubClient.CompactHeader(weights.Select(GgmlRows.Logical).ToArray()));
        foreach (var weight in weights)
        {
            using var input = File.OpenRead(weight.File);
            input.Position = weight.Offset;
            var bytes = new byte[checked((int)weight.Length)];
            input.ReadExactly(bytes);
            if (weight.Ggml is not { } encoding) output.Write(bytes);
            else
            {
                var values = new float[checked((int)(GgmlRows.Logical(weight).Length / sizeof(float)))];
                GgmlQuantization.Unpack(encoding, bytes, values);
                output.Write(MemoryMarshal.AsBytes(values.AsSpan()));
            }
        }
    }
}
