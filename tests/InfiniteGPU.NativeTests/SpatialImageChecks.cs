using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using SkiaSharp;
using static TorchSharp.torch;

internal static class SpatialImageChecks
{
    internal static void Verify()
    {
        set_num_threads(1);
        using var inference = inference_mode();
        using var scope = NewDisposeScope();
        var config = new SpatialEncoderConfiguration(4, 4, 2, 8, 4, 2, 2, [0, 2, 3]);
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Spatial-");
        try
        {
            using var bitmap = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            bitmap.Erase(new SKColor(255, 0, 0, 128));
            bitmap.SetPixel(0, 0, new SKColor(0, 255, 0, 0));
            using (var stream = File.Create(Path.Combine(root.FullName, "input.image")))
                bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
            var pixels = SpatialImageInput.Normalize(bitmap, 4, 4, default);
            if (Math.Abs(pixels[0, 0, 1, 1].item<float>() - (128f / 255 - .485f) / .229f) > 1e-6 ||
                Math.Abs(pixels[0, 1, 0, 0].item<float>() + .456f / .224f) > 1e-6)
                throw new InvalidDataException("Incorrect alpha premultiplication.");

            var entries = Weights(config);
            var limits = new PipelineRuntimeLimits();
            var job = new PipelineJob("test/vision", "", "image-to-3d", 0, [], [], 1, PipelineBundle.Runtime, limits);
            var stages = Enumerable.Range(0, config.Blocks + 1).Select(i => new PipelineStage(i, 1, 0, 0)).ToArray();
            var reference = Run(-1) ?? throw new InvalidDataException("Missing image features.");
            CheckDecodeOrder(root, job, config);
            if (!reference.shape.AsSpan().SequenceEqual([1L, config.Tokens, 32L]) || !reference.isfinite().all().item<bool>())
                throw new InvalidDataException("Invalid image feature shape.");
            for (int i = 0; i < stages.Length; i++)
            {
                var result = Run(i);
                if (i < config.Blocks)
                {
                    if (result is not null) throw new InvalidDataException("Unexpected stage result.");
                    File.Move(Path.Combine(root.FullName, "result.bin"), Path.Combine(root.FullName, "input.activation"), true);
                }
                else
                {
                    if (result is null) throw new InvalidDataException("Missing partial image features.");
                    var error = (reference - result).abs().max().item<float>();
                    if (!float.IsFinite(error) || error > 1e-5f)
                        throw new InvalidDataException($"Different partial image features: {error}.");
                    Console.WriteLine($"Maximum absolute error {error}.");
                }
            }
            Console.WriteLine("PASS spatial image alpha, registers, ordered intermediate features and every tiled stage cut.");

            Tensor? Run(int index)
            {
                var selected = entries.Where(x => index < 0 || x.Block == index).ToArray();
                if (index != config.Blocks)
                {
                    using var output = File.Create(Path.Combine(root.FullName, "model.safetensors"));
                    output.Write(HubClient.CompactHeader(selected.Select(p => p.Weight).ToArray()));
                    foreach (var e in selected) output.Write(e.Value.bytes);
                }
                var parameters = new PipelineParameters(job, [], index < 0 ? null : new(stages, index));
                var budget = index < 0 ? limits : limits with { PrefillChunkTokens = 1 };
                using var weights = new ModelWeights(new SafeTensorArchive(root.FullName), default, streamFromBytes: index < 0 ? 0 : 1);
                var context = new StageContext(root.FullName, root.FullName, weights, parameters, budget, default);
                if (index != config.Blocks)
                {
                    // Legacy leases omitted the learned table metadata. The
                    // newly bound grid must agree across all grouped cuts.
                    var grid = index < 0 ? config : config with { PositionTable = new(2, 2, true) };
                    return new SpatialImageEncoder(context, grid, config.HiddenSize * 4).Run();
                }
                using var input = new ActivationStream(context, false);
                var fused = input.Read(1)[0];
                input.ExpectEnd();
                return fused;
            }
        }
        finally { root.Delete(true); }
    }

    private static void CheckDecodeOrder(DirectoryInfo root, PipelineJob job, SpatialEncoderConfiguration config)
    {
        var folder = root.CreateSubdirectory("oversized").FullName;
        using (var picture = new SKBitmap(8, 8))
        using (var stream = File.Create(Path.Combine(folder, "input.image")))
            picture.Encode(stream, SKEncodedImageFormat.Png, 100);
        var limits = job.Limits! with { MaxImagePixels = 16 };
        // Only weight reads see cancellation. Any eager tensor access before the worker's
        // independent pixel check would raise OperationCanceledException and fail this test.
        using var guard = new ModelWeights(new SafeTensorArchive(root.FullName), new CancellationToken(canceled: true));
        var context = new StageContext(folder, root.FullName, guard, new(job, []), limits, default);
        try { new SpatialImageEncoder(context, config).Run(); }
        catch (InvalidDataException e) when (e.Message.Contains(nameof(limits.MaxImagePixels), StringComparison.Ordinal))
        {
            Console.WriteLine("PASS source verified before reading any image weight.");
            return;
        }
        throw new InvalidDataException("The pixel budget was not checked before mapping image weights.");
    }

    internal sealed record Entry(int Block, WeightSlice Weight, Tensor Value);

    internal static List<Entry> Weights(SpatialEncoderConfiguration c)
    {
        var entries = new List<Entry>();
        using var random = new Generator(29, CPU);
        int block = 0;
        int hidden = c.HiddenSize;
        void Add(string name, params long[] dimensions)
        {
            var value = randn(dimensions, generator: random).mul_(.1);
            if (name.EndsWith(".lambda1") || name.Contains(".norm")) value.add_(1);
            entries.Add(new(block, new(name, "", 0, value.bytes.Length, "F32", dimensions), value));
        }
        void Linear(string name, int rows, int columns)
        {
            Add(name + ".weight", rows, columns);
            Add(name + ".bias", rows);
        }

        const string stem = "backbone.embeddings.";
        Add(stem + "cls_token", 1, 1, hidden);
        Add(stem + "register_tokens", 1, c.NumRegisterTokens, hidden);
        Add(stem + "position_embeddings", 1, c.Tokens - c.NumRegisterTokens, hidden);
        Add(stem + "patch_embeddings.projection.weight", hidden, 3, c.PatchSize, c.PatchSize);
        Add("patch_encoder.learnable_model.weight", hidden, 4, c.PatchSize, c.PatchSize);
        Add("patch_encoder.learnable_paddings", 1 + c.NumRegisterTokens, hidden);
        for (int i = 0; i < c.NumHiddenLayers; ++i)
        {
            block = i + 1;
            string prefix = $"backbone.encoder.layer.{i}.";
            foreach (var name in new[] { "norm1.weight", "norm2.weight", "layer_scale1.lambda1", "layer_scale2.lambda1" })
                Add(prefix + name, hidden);
            foreach (var name in new[] { "attention.query", "attention.key", "attention.value", "output.dense" })
                Linear(prefix + "attention." + name, hidden, hidden);
            Linear(prefix + "mlp.fc1", hidden * 4, hidden);
            Linear(prefix + "mlp.fc2", hidden, hidden * 4);
        }
        return entries;
    }
}
