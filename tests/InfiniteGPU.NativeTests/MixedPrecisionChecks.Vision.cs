using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;

internal static partial class MixedPrecisionChecks
{
    private static async Task VisionAsync()
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Axial-");
        try
        {
            WriteModel(root, true);
            File.WriteAllText(Path.Combine(root.FullName, "processor_config.json"), """
                {"image_processor":{"patch_size":2,"temporal_patch_size":2,"merge_size":2,"max_image_tokens":12}}
                """);
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            var archive = new SafeTensorArchive(root.FullName);
            await CheckRouteCacheAsync(root, hub, bundle);
            await VideoAsync(root, hub, bundle);
            var single = await Forward(1, [0]);
            var split = await Forward(1, [0, 1, 3, 4, 5, 7, 9]);
            var autoregressive = await Forward(3, [0]);
            var feedback = await Forward(3, [0, 1, 3, 4]);
            var streamed = await Forward(1, [0], threshold: 2);
            var streamedTail = await Forward(3, [0, 1, 3, 4], threshold: ProjectionTiles.All);
            if (single.Text != split.Text || autoregressive.Text != feedback.Text ||
                streamed.Text != single.Text || streamedTail.Text != feedback.Text ||
                single.InputUnits != split.InputUnits || single.OutputUnits != 1 || feedback.OutputUnits != 3 ||
                string.IsNullOrEmpty(single.Text) || !feedback.Text!.StartsWith(single.Text, StringComparison.Ordinal))
                throw new InvalidDataException("Mixed-precision vision generation changed across stage boundaries.");
            Console.WriteLine($"Axial tower + gated decoder. Same single token in 1/7 stages, same 3 tokens in 1/4 stages: {feedback.Text}.");
            var omitted = await Forward(3, [0], image: false);
            var prompt = await Forward(3, [0], image: false, textOnly: true);
            var omittedSingle = await Forward(1, [0], image: false);
            var omittedSplit = await Forward(1, [0, 1, 3, 4, 5, 7, 9], image: false);
            var splitText = await Forward(1, [0, 1, 3], image: false, textOnly: true);
            if (prompt.Text != omitted.Text || prompt.InputUnits != omitted.InputUnits ||
                splitText.Text != omittedSingle.Text || splitText.InputUnits != omittedSingle.InputUnits ||
                splitText.Text != omittedSplit.Text || splitText.InputUnits != omittedSplit.InputUnits ||
                splitText.InputUnits != 3 || single.InputUnits <= splitText.InputUnits)
                throw new InvalidDataException("Text-only routing changed the prompt or output.");
            Console.WriteLine("PASS text-only prompts match the optional image path, with no tower weights.");
            var flexible = await Forward(3, [0], adaptive: true);
            var cut = await Forward(3, [0, 1, 2, 3, 4], threshold: ProjectionTiles.All, adaptive: true);
            var empty = await Forward(3, [0, 1, 3, 4], image: false, adaptive: true);
            var legacy = await Forward(3, [0, 1, 3, 4], image: false, adaptive: true, legacy: true);
            if (flexible.InputUnits != 9 || flexible.Text != cut.Text || flexible.InputUnits != cut.InputUnits ||
                empty.Text != prompt.Text || empty.InputUnits != prompt.InputUnits ||
                legacy.Text != prompt.Text || legacy.InputUnits != prompt.InputUnits)
                throw new InvalidDataException("A rectangular grid or a missing optional image changed the prompt.");
            Console.WriteLine("PASS 24 rectangular patches, one or five stages, native and streamed over partial attention windows.");

            async Task<PipelineReply> Forward(int count, int[] starts, bool image = true, bool textOnly = false,
                long threshold = 0, bool adaptive = false, bool legacy = false)
            {
                string task = textOnly ? "text-generation" : "image-text-to-text";
                var route = bundle.ForTask(task, count);
                var network = route.Network!;
                var catalog = bundle.ForCatalog().ForTask(task, count);
                if (catalog.Network!.Blocks != network.Blocks || catalog.Layout!.Blocks.Length != network.Blocks)
                    throw new InvalidDataException("Prompt route not preserved by the compact catalog.");
                var stageDirectory = root.CreateSubdirectory($"{count}_{starts.Length}_{image}_{textOnly}_{threshold}_{adaptive}_{legacy}");
                var stages = starts.Select((first, i) => new PipelineStage(first,
                    (i + 1 == starts.Length ? network.Blocks : starts[i + 1]) - first, 0, 0)
                    { StreamFromBytes = threshold }).ToArray();
                var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 2 };
                if (adaptive)
                {
                    var tower = network.Gated!.VisionConfig!;
                    int rows = tower.ImageGridRows(limits.MaxImagePixels, limits.MaxImageSide, 8, 12);
                    if (rows != 24 || tower.ImageGridRows(limits.MaxImagePixels, limits.MaxImageSide) != 48)
                        throw new InvalidDataException("The catalog missed the adaptive image processor.");
                    limits = limits with { InputGridRows = rows };
                }
                var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes,
                    legacy || textOnly ? [] : [new("image", "image", Optional: true), new("prompt", "text", Optional: true)],
                    [], count, PipelineBundle.Runtime, limits);
                var seen = new HashSet<string>();
                PipelineReply reply = new(false);
                for (int i = 0; i < starts.Length; i++)
                {
                    var path = stageDirectory.CreateSubdirectory(i.ToString()).FullName;
                    string model = Directory.CreateDirectory(Path.Combine(path, "model")).FullName;
                    var stage = stages[i];
                    await hub.MaterializeAsync(route, new(stage.First, stage.Count), new(), model, default);
                    var assigned = new SafeTensorArchive(model);
                    if (assigned.Tensors.Any(t => !seen.Add(t.Name))) throw new InvalidDataException("Duplicated stage weights.");
                    if (textOnly && (File.Exists(Path.Combine(model, "processor_config.json")) ||
                        assigned.Tensors.Any(t => t.Name.StartsWith("model.vision", StringComparison.Ordinal))))
                        throw new InvalidDataException("Prompt-only stage downloaded visual data.");
                    if (i == 0 && image)
                    {
                        using var bitmap = new SKBitmap(adaptive ? 12 : 4, adaptive ? 8 : 4);
                        for (int y = 0; y < bitmap.Height; y++)
                            for (int x = 0; x < bitmap.Width; x++)
                                bitmap.SetPixel(x, y, new SKColor((byte)(x * 50 % 256), (byte)(y * 50 % 256), 128));
                        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                        File.WriteAllBytes(Path.Combine(path, "input.image"), png.ToArray());
                    }
                    else if (i > 0) File.Move(Path.Combine(stageDirectory.FullName, (i - 1).ToString(), "result.bin"),
                        Path.Combine(path, "input.activation"));
                    var parameters = new PipelineParameters(job, [], new(stages, i));
                    int embedding = network.Gated!.Embedding;
                    if (stage.First <= embedding && stage.First + stage.Count > embedding)
                        parameters.Inputs["prompt"] = JsonSerializer.SerializeToElement("v5 v31");
                    if (image)
                        parameters.Inputs["image"] = i == 0 ? JsonSerializer.SerializeToElement(true) :
                            JsonSerializer.SerializeToElement("image-reference");
                    else if (!textOnly && !legacy && starts.Length > 1 && stage.First <= embedding)
                        CheckOmittedImage(path, parameters, stage.First, embedding);
                    reply = PipelineRunner.Run(path, new(1, parameters));
                    if (!reply.Ok) throw new InvalidDataException(reply.Error);
                }
                int expected = archive.Tensors.Count(t => !textOnly || !t.Name.StartsWith("model.vision", StringComparison.Ordinal));
                if (seen.Count != expected) throw new InvalidDataException("Unexpected stage weights.");
                return reply;
            }
        }
        finally { root.Delete(true); }
    }

    private static void CheckOmittedImage(string path, PipelineParameters parameters, int start, int embedding)
    {
        void Reject(PipelineParameters invalid)
        {
            try { PipelineRunner.Run(path, new(1, invalid)); }
            catch (InvalidDataException)
            {
                // A video-capable encoder opens its output stream before reading the first frame.
                File.Delete(Path.Combine(path, "result.bin"));
                return;
            }
            throw new InvalidDataException("A missing or invalid image was accepted.");
        }

        var bound = new Dictionary<string, JsonElement>(parameters.Inputs) { ["image"] = JsonSerializer.SerializeToElement(true) };
        Reject(parameters with { Inputs = bound });
        Reject(parameters with { Pipeline = parameters.Pipeline with { Inputs = [new("image", "image")] } });
        if (start == 0) return;
        if (start == embedding) Reject(parameters with { Inputs = [] });
        string file = Path.Combine(path, "input.activation");
        var frame = File.ReadAllBytes(file);
        // IGPA header followed by two zero Int32 vectors of length one.
        if (frame.Length != 45 || BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(5)) != start)
            throw new InvalidDataException("Unexpected empty image activation.");
        File.WriteAllBytes(file, [.. frame, 0]);
        Reject(parameters);
        frame[^1] = 1;
        File.WriteAllBytes(file, frame);
        Reject(parameters);
        frame[^1] = 0;
        File.WriteAllBytes(file, frame);
    }

    private static async Task CheckRouteCacheAsync(DirectoryInfo root, HubClient hub, PipelineBundle bundle)
    {
        var cache = root.CreateSubdirectory("cache").FullName;
        var range = new LayerRange(1, 1);
        for (int pass = 0; pass < 2; pass++)
            foreach (bool text in new[] { false, true })
            {
                var route = bundle.ForTask(text ? "text-generation" : "image-text-to-text", 1);
                var path = root.CreateSubdirectory($"route-{pass}-{text}").FullName;
                long bytes = await TensorCache.StagePipelineAsync(cache, 16L << 20, route, range, path,
                    ct => hub.MaterializeAsync(route, range, new(), path, ct), default);
                var tensors = new SafeTensorArchive(path).Tensors;
                if ((bytes > 0) != (pass == 0) || !tensors.Any() ||
                    tensors.Any(t => !route.Network!.Includes(t.Name, range)))
                    throw new InvalidDataException("A text stage shares an incompatible cached visual block.");
            }
    }

    private static IReadOnlyCollection<TensorShape> VisionWeights(GatedDecoderGeometry geometry)
    {
        const string prefix = GatedDecoderGeometry.Vision;
        var tower = geometry.VisionConfig!;
        int width = tower.HiddenSize;
        var shapes = new List<TensorShape>();
        void Add(string name, string kind, params long[] dimensions) =>
            shapes.Add(new(name, dimensions) { StorageType = kind });
        void Norm(string name)
        {
            Add(name + ".weight", "BF16", width);
            Add(name + ".bias", "BF16", width);
        }
        void Mx(string key, int rows, int columns)
        {
            Add(key + ".weight", "F8_E4M3", rows, columns);
            Add(key + ".weight_scale_inv", "U8", rows, columns / 32);
            Add(key + ".bias", "BF16", rows);
        }
        Add(prefix + "patch_embedder.patch_embedding.weight", "BF16", width, tower.Channels);
        Add(prefix + "patch_embedder.position_embedding_table.weight", "BF16", tower.Patches, width);
        Norm(prefix + "ln_pre");
        for (int i = 0; i < tower.NumHiddenLayers; i++)
        {
            string root = prefix + $"layers.{i}.";
            Norm(root + "norm1");
            Norm(root + "norm2");
            foreach (string op in new[] { "q_proj", "k_proj", "v_proj", "proj" })
                Mx(root + "attn." + op, width, width);
            Add(root + "mlp.fc1.weight", "U8", tower.IntermediateSize, width / 2);
            Add(root + "mlp.fc1.weight_scale", "F8_E4M3", tower.IntermediateSize, width / 16);
            Add(root + "mlp.fc1.weight_scale_2", "F32", 1);
            Add(root + "mlp.fc1.bias", "BF16", tower.IntermediateSize);
            Mx(root + "mlp.fc2", width, tower.IntermediateSize);
        }
        Norm(prefix + "ln_post");
        Add("model.vision_adapter.fc1.weight", "BF16", geometry.ProjectorHiddenSize, geometry.OutHiddenSize);
        Add("model.vision_adapter.fc2.weight", "BF16", geometry.ProjectorHiddenSize, geometry.ProjectorHiddenSize);
        Add("model.vision_projection.weight", "BF16", geometry.TextConfig.HiddenSize, geometry.ProjectorHiddenSize);
        return shapes;
    }

    private static void VisualData(WeightSlice item, Span<byte> data, Random random)
    {
        switch (item.DType)
        {
            case "F32":
                BinaryPrimitives.WriteSingleLittleEndian(data, .02f);
                break;
            case "BF16":
                if (item.Name.EndsWith(".bias", StringComparison.Ordinal)) break;
                for (int i = 0; i < data.Length; i += 2)
                {
                    float value = item.Dimensions.Length == 1 ? 1 : (random.NextSingle() - .5f) * .2f;
                    BinaryPrimitives.WriteUInt16LittleEndian(data[i..], (ushort)(BitConverter.SingleToUInt32Bits(value) >> 16));
                }
                break;
            case "U8":
                if (item.Name.EndsWith("_scale_inv", StringComparison.Ordinal)) data.Fill(127);
                else random.NextBytes(data);
                break;
            case "F8_E4M3":
                if (item.Name.EndsWith("_scale", StringComparison.Ordinal)) data.Fill(0x38);
                else foreach (ref byte value in data) value = (byte)(random.Next(16, 29) + 128 * random.Next(2));
                break;
        }
    }
}
