using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static class SchemaChecks
{
    internal static async Task VerifyAsync(string root, CancellationToken ct)
    {
        int count = 0, failed = 0;
        string? example = null;
        foreach (var group in new[] { "models", "normalized" })
        {
            string folder = Path.Combine(root, group);
            if (!Directory.Exists(folder)) continue;
            foreach (var weights in Directory.EnumerateFiles(folder, "model.safetensors", SearchOption.AllDirectories))
            {
                string directory = Path.GetDirectoryName(weights)!;
                bool diffusion = File.Exists(Path.Combine(directory, "model_index.json"));
                string path = Path.Combine(directory, diffusion ? "model_index.json" : "config.json");
                if (!File.Exists(path)) continue;
                try
                {
                    var archive = new SafeTensorArchive(directory);
                    var config = JsonNode.Parse(await File.ReadAllBytesAsync(path, ct))!;
                    var binding = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), archive.Tensors);
                    var layout = binding.Network.Measure(archive.Tensors, 0);
                    if (layout.Blocks.Length == 0 || binding.Program.Tasks.Length == 0)
                        throw new InvalidDataException("Missing executable plan.");
                    if (!diffusion)
                    {
                        config["model_type"] = "private_architecture_" + Guid.NewGuid().ToString("N");
                        var alternative = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), archive.Tensors);
                        if (!binding.Program.Tasks.SequenceEqual(alternative.Program.Tasks) ||
                            binding.Network.Family != alternative.Network.Family)
                            throw new InvalidDataException("The selected graph depends on a name rather than its parameters.");
                    }
                    Console.WriteLine($"PASS {binding.Program.Implementation} {layout.Blocks.Length} blocks, {string.Join(", ", binding.Program.Tasks)}");
                    if (binding.Program.Implementation == "vit" && archive.Contains("classifier.bias")) example = directory;
                    count++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    Console.WriteLine($"FAIL {Directory.GetParent(directory)!.Name} {ex}");
                }
            }
        }
        if (example != null) await RenamedAsync(example, ct);
        if (count < 1 || failed != 0) throw new InvalidDataException($"{failed} failures, {count} successful bindings.");
        Console.WriteLine($"PASS {count} checkpoint descriptions verified.");
    }

    private static async Task RenamedAsync(string directory, CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Inspection-");
        try
        {
            var source = temp.CreateSubdirectory("hub");
            string weights = Path.Combine(source.FullName, Guid.NewGuid().ToString("N") + ".safetensors");
            File.Copy(Path.Combine(directory, "model.safetensors"), weights);
            using (var missing = new HubClient(new RepositoryFixture(source.FullName)))
            {
                try
                {
                    await missing.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
                    throw new InvalidDataException("Accepted weights without an architecture description.");
                }
                catch (NotSupportedException ex) when (ex.Message == TensorProgram.Missing) { }
            }

            var config = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "config.json"), ct))!;
            config["model_type"] = "user_architecture_" + Guid.NewGuid().ToString("N");
            config["architectures"] = new JsonArray("UserClassificationModel");
            config.AsObject().Remove("num_hidden_layers");
            config.AsObject().Remove("hidden_size");
            await File.WriteAllTextAsync(Path.Combine(source.FullName, "config.json"), config.ToJsonString(), ct);
            File.Copy(Path.Combine(directory, "preprocessor_config.json"), Path.Combine(source.FullName, "preprocessor_config.json"));
            using var hub = new HubClient(new RepositoryFixture(source.FullName));
            var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            var network = bundle.Network!;
            if (!bundle.Supports("image-classification") || bundle.Supports("object-detection") || network.Layers <= 0)
                throw new InvalidDataException("Invalid output capability.");
            string model = temp.CreateSubdirectory("materialized").FullName;
            await hub.MaterializeAsync(bundle, new(0, network.Blocks), new(), model, ct);

            string image = Path.Combine(temp.FullName, "example.png");
            using (var bitmap = new SkiaSharp.SKBitmap(64, 64))
            {
                bitmap.Erase(SkiaSharp.SKColors.Red);
                using var output = File.Create(image);
                using var content = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                content.SaveTo(output);
            }
            string Classify(string path) => ModelChecks.Run(path, "image-classification", "{\"image\":true}", ["3", "4", image]);
            string expected = Classify(directory);
            if (Classify(model) != expected) throw new InvalidDataException("Renaming the model changed its output.");
            var tensor = new SafeTensorArchive(model).Resolve("classifier.bias");
            if (tensor.DType != "F32") throw new InvalidDataException("Expected a float classifier bias.");
            // Change only a copied tensor, never the source fixture or cached checkpoint.
            using (var file = new FileStream(Path.Combine(model, tensor.File), FileMode.Open, FileAccess.Write, FileShare.None))
            {
                file.Position = tensor.Offset;
                byte[] replacement = new byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(replacement, 1000f);
                file.Write(replacement);
            }
            if (Classify(model) == expected) throw new InvalidDataException("Classification ignored the changed tensor.");
            Console.WriteLine("PASS missing description rejected, unknown type and file name resolved, changing one weight changes classification.");
        }
        finally { temp.Delete(true); }
    }
}
