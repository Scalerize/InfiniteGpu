using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    internal const string Components = """
        {"scheduler":["diffusers","FlowMatchEulerDiscreteScheduler"],"tokenizer":["transformers","T5Tokenizer"],
         "text_encoder":["transformers","T5EncoderModel"],"transformer":["diffusers","WanTransformer3DModel"],
         "vae":["diffusers","AutoencoderKLWan"]}
        """;

    private static async Task ComponentsAsync(CancellationToken ct)
    {
        await HeadersAsync(ct);
        await DependenciesAsync(null, ct);
        await ProjectionRowsAsync(ct);
        await AdapterRowsAsync(ct);
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-VideoModel-");
        try
        {
            foreach (bool shared in new[] { true, false })
            {
                var stage = root.CreateSubdirectory(shared ? "shared" : "local");
                string checkpoint = stage.CreateSubdirectory("source").FullName;
                new ImageClassificationFixture().NoiseSnapshot(checkpoint, shared);
                if (shared) CheckVolumes(checkpoint, ct);
                using var hub = new HubClient(new RepositoryFixture(checkpoint));
                var model = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct))
                    .ForTask("text-to-video", 32);
                if (model.Network?.Denoising is not { TextLayers: 3, Blocks: 8 } path || path.SharedBias != shared ||
                    !model.Network.TextConditionOnly || model.Supports("image-to-video"))
                    throw new InvalidDataException("A video model selected the wrong conditioning path.");
                var direct = await RunAsync([4, 1, 3], 0);
                var grouped = await RunAsync([1, 2, 1, 1, 3], 1);
                var parts = await RunAsync([1, 1, 1, 1, 1, 3], 1, extended: true);
                foreach (var estimate in new[] { grouped, parts })
                {
                    float error = direct.Zip(estimate, (a, b) => MathF.Abs(a - b)).Max();
                    if (estimate.Length != direct.Length || !(error <= 1e-5f))
                        throw new InvalidDataException($"Changed latent positions, error {error:E4}.");
                }
                Console.WriteLine($"PASS custom component graph, shared bias={shared}, three layouts, {direct.Length} latent values.");
                await CheckFailuresAsync(checkpoint, ct);
                if (shared) await CheckVocabularyAsync(checkpoint, stage.FullName, ct);

                async Task<float[]> RunAsync(int[] counts, long stream, bool extended = false)
                {
                    var limits = new PipelineRuntimeLimits
                    {
                        DiffusionSteps = 2, DiffusionGuidance = 3, DiffusionSeed = 42, DiffusionTextLength = 12,
                        DiffusionVideoWidth = 6, DiffusionVideoHeight = 4, DiffusionVideoFrames = 3, PrefillChunkTokens = 3
                    };
                    var job = new PipelineJob(model.Repository, model.Revision, "text-to-video", model.Bytes, [], [], 32,
                        PipelineBundle.Runtime, limits) { ExtendedStreaming = extended };
                    var inputs = new Dictionary<string, JsonElement> { ["prompt"] = JsonSerializer.SerializeToElement("v1 v4 v8") };
                    int first = 0;
                    var plan = new PipelineStage[counts.Length];
                    for (int i = 0; i < counts.Length; ++i)
                    {
                        plan[i] = new(first, counts[i], 384 * MiB, model.Bytes) { StreamFromBytes = stream };
                        first += counts[i];
                    }
                    var temp = stage.CreateSubdirectory($"layout-{counts.Length}");
                    string Folder(string name) => temp.CreateSubdirectory(name).FullName;
                    var chain = new OfflineStageChain(job, inputs, plan, 1, 1, false, Folder, _ => { });
                    for (int i = 0; i < plan.Length - 1; ++i)
                    {
                        string folder = Folder($"weights-{i}");
                        var range = new LayerRange(plan[i].First, plan[i].Count);
                        await hub.MaterializeAsync(model, range, new HubReadPolicy(), folder, ct);
                        var archive = new SafeTensorArchive(folder);
                        string name = DenoisingStack.Stack + "0" + DenoisingStack.Bias;
                        bool needsBias = range.End > 1 && range.Start < (shared ? path.Denoise : 2);
                        if (archive.Contains(name) != needsBias || archive.Tensors.Any(t => !model.Network.Includes(t.Name, range)))
                            throw new InvalidDataException("An assignment has the wrong attention bias.");
                        chain.Run(i, folder, false, ct);
                    }
                    byte[] data = await File.ReadAllBytesAsync(Path.Combine(Folder($"stage-{plan.Length - 2}-0"), "result.bin"), ct);
                    if (data.Length != 41 + 3 * 3 * 4 * 6 * 4) throw new InvalidDataException("Invalid volume length.");
                    return MemoryMarshal.Cast<byte, float>(data.AsSpan(41)).ToArray();
                }
            }
        }
        finally { root.Delete(true); }
        if (Tensor.TotalCount != count) throw new InvalidDataException("A diffusion stage retained a tensor.");
    }

    private static async Task CheckVocabularyAsync(string checkpoint, string output, CancellationToken ct)
    {
        string folder = Path.Combine(checkpoint, "tokenizer");
        File.Delete(Path.Combine(folder, "tokenizer.json"));
        File.WriteAllBytes(Path.Combine(folder, "spiece.model"), new SentencePieceFixture(false).Proto());
        File.WriteAllText(Path.Combine(folder, "tokenizer_config.json"), """{"add_eos_token":true}""");
        using var hub = new HubClient(new RepositoryFixture(checkpoint));
        var catalog = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct)).ForCatalog();
        if (catalog.SentencePiece?.Folder != SentencePieceFolder.Tokenizer)
            throw new InvalidDataException("A video tokenizer escaped its component directory.");
        var file = catalog.Files.Single(f => f.Name == "tokenizer.json");
        string materialized = Path.Combine(output, file.Name);
        await hub.DownloadAsync(catalog, file, materialized, ct);
        if (!File.ReadAllBytes(materialized).SequenceEqual(SentencePieceVocabulary.FromDirectory(folder)!))
            throw new InvalidDataException("The video tokenizer changed during materialization.");
        Console.WriteLine("PASS converted SentencePiece component and sidecar from pinned subdirectory.");
    }

    private static async Task CheckFailuresAsync(string checkpoint, CancellationToken ct)
    {
        foreach ((string file, string? content) in new (string, string?)[]
        {
            ("model_index.json", "{}"), ("model_index.json", Components.Replace("T5EncoderModel", "CustomPythonModel")),
            ("model_index.json", Components.Replace("{", """{"transformer_2":["diffusers","WanTransformer3DModel"],""")),
            ("model_index.json", Components.Replace("{", """{"other":["custom","UnknownComponent"],""")),
            ("model_index.json", Components.Replace("{", """{"_class_name":"WanPipeline",""")
                .Replace("T5EncoderModel", "CustomPythonModel")),
            ("model_index.json", Components.Replace("{", """{"_class_name":"WanPipeline","other":["custom","UnknownComponent"],""")),
            ("model_index.json", Components.Replace("{", """{"_class_name":"StableDiffusionPipeline",""")),
            ("model_index.json", Components.Replace("{", """{"expand_timesteps":"wrong-type",""")),
            ("model_index.json", Components.Replace("{", """{"_class_name":"WanImageToVideoPipeline",""")),
            ("transformer/config.json", null), ("text_encoder/config.json", """{"d_model":13}"""),
            ("tokenizer/tokenizer.json", null),
            ("vae/config.json", """{"z_dim":3,"scale_factor_spatial":0}"""),
            ("scheduler/scheduler_config.json", """{"_class_name":"UniPCMultistepScheduler"}"""),
            ("scheduler/scheduler_config.json", """{"_class_name":"FlowMatchEulerDiscreteScheduler","num_train_timesteps":null}"""),
            ("scheduler/scheduler_config.json", """{"_class_name":"FlowMatchEulerDiscreteScheduler","invert_sigmas":true}"""),
            ("scheduler/scheduler_config.json", """{"_class_name":"UnknownScheduler"}""")
        })
        {
            string path = Path.Combine(checkpoint, file);
            byte[] original = await File.ReadAllBytesAsync(path, ct);
            if (content == null) File.Delete(path);
            else await File.WriteAllTextAsync(path, content, ct);
            try
            {
                using var hub = new HubClient(new RepositoryFixture(checkpoint));
                _ = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
                throw new InvalidDataException("Incompatible video model was selected.");
            }
            catch (NotSupportedException error) when (!string.IsNullOrEmpty(error.Message)) { }
            finally { await File.WriteAllBytesAsync(path, original, ct); }
        }
    }
}
