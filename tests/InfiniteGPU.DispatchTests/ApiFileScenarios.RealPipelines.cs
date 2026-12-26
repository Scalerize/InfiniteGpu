#if DISPATCH_REAL_PIPELINES
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.ClusterTests;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.OnnxClusterTests;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Windows only. Supply -p:EnableRealPipelines=true at build time. The ordinary suite neither
    // stages the node nor loads model data. All checkpoints are local and pinned to reviewed revisions.
    private sealed record Checkpoint(string Name, string Repository, string Revision, string Pipeline, bool Template)
    {
        internal (PipelineBundle Bundle, DirectoryInfo Directory) Read(string root)
        {
            if (Name is "seg" or "videomae" || Pipeline is "text-to-image" or "image-to-image" or "text-to-video" or "image-to-video")
                root = Path.Combine(Path.GetDirectoryName(root)!, "normalized");
            var directory = new DirectoryInfo(Path.Combine(root, Repository.Replace('/', '_'), Revision));
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Missing local checkpoint {Repository}@{Revision}.");
            var files = new List<PipelineFile>();
            foreach (var file in directory.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    file.Extension is not (".json" or ".txt" or ".jinja" or ".model" or ".safetensors") ||
                    file.Length == 0)
                    throw new InvalidDataException("Unexpected file in a local model.");
                files.Add(new PipelineFile(file.Name, file.Name, file.Length, null));
            }
            bool diffusion = files.Any(f => f.Name == "model_index.json");
            var fileName = diffusion ? "model_index.json" : "config.json";
            Require(files.Any(f => f.Name == "model.safetensors") && files.Any(f => f.Name == fileName));
            using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.FullName, fileName)));
            var architecture = diffusion ? DiffusionArchitecture.Read(config.RootElement)
                : Present(config.RootElement.GetProperty("model_type").GetString());
            var bundle = new PipelineBundle(Repository, Revision, Pipeline, architecture, "offline-test", files);
            var archive = new Compute.Models.SafeTensorArchive(directory.FullName);
            var binding = TensorSchema.Bind(config.RootElement, archive.Tensors);
            Require(binding.Program.Supports(Pipeline));
            if (binding.ResolvedConfig != null)
            {
                int index = files.FindIndex(file => file.Name == "config.json");
                files[index] = files[index] with { Content = binding.ResolvedConfig, Bytes = binding.ResolvedConfig.Length };
            }
            var network = binding.Network;
            // Exercise the same per-task output heads and stage index as Hub inspection.
            var metadata = files.Where(f => !HubClient.IsCheckpointSource(f)).Sum(f => f.Bytes);
            var tensors = network.StageIndex(archive.Tensors.ToArray());
            var layout = network.Measure(tensors, metadata);
            bundle = (bundle with
            {
                Architecture = binding.Program.Implementation, Network = layout.Network, Layout = layout,
                Program = binding.Program, Index = tensors
            }).MeasurePaths(tensors, metadata);
            Require(bundle.Bytes > 0);
            return (bundle, directory);
        }
    }

    private static readonly Checkpoint[] RealModels =
    [
        new("mask", "google/bert_uncased_L-2_H-128_A-2", "30b0a37ccaaa32f332884b96992754e246e48c5f", "fill-mask", true),
        new("swin", "microsoft/swin-tiny-patch4-window7-224", "d00d478bfaf1f417d34a1186673ad4b4be264c51", "image-classification", true),
        new("resnet", "microsoft/resnet-18", "65a5785d9156231087c481e0c7dd33a5ff6f7e3e", "image-classification", true),
        new("detr", "facebook/detr-resnet-50", "1d5f47bd3bdd2c4bbfa585418ffe6da5028b4c0b", "object-detection", false),
        new("sd", "hf-internal-testing/tiny-stable-diffusion-torch", "a88cdfbd91f96ec7f61eb7484b652ff0f4ee701d", "text-to-image", true),
        new("sd-edit", "hf-internal-testing/tiny-stable-diffusion-torch", "a88cdfbd91f96ec7f61eb7484b652ff0f4ee701d", "image-to-image", false),
        new("svd", "Jingya/tiny-stable-video-diffusion-img2vid", "bb6116dc7b38512f4681bd77ad62a2def75f1a3d", "image-to-video", true),
        new("wan", "optimum-intel-internal-testing/tiny-random-wan2.2-ti2v", "05965448509e99539349270a11f8ca4d856e44d6", "text-to-video", true),
        new("wan-image", "optimum-intel-internal-testing/tiny-random-wan2.2-ti2v", "05965448509e99539349270a11f8ca4d856e44d6", "image-to-video", false),
        new("distil", "distilbert/distilbert-base-uncased-finetuned-sst-2-english", "714eb0fa89d2f80546fda750413ed43d93601a13", "text-classification", true),
        new("smolvideo2", "HuggingFaceTB/SmolVLM2-256M-Video-Instruct", "9cda5c165b28c68a52e9bb542d2b89f0f6963709", "video-text-to-text", true),
        new("vit", "WinKawaks/vit-tiny-patch16-224", "77d1485af66b34d4ed0fe95dbb0c60c7496f950b", "image-classification", false),
        new("t5", "google-t5/t5-small", "df1b051c49625cf57a3d0d8d3863ed4d13564fe4", "text2text-generation", true),
        new("smolvideo", "HuggingFaceTB/SmolVLM-256M-Instruct", "d039ab0d4b9311b617e8ffec1d06c8464364aeb3", "video-text-to-text", true),
        new("seg", "nielsr/segformer-b0-finetuned-segments-sidewalk", "3805bb23b5a8283ad0c21863b7dea9ebb2969ab5", "image-segmentation", true),
        new("videomae", "nateraw/videomae-base-finetuned-ucf101", "4e9403d1f9cee36c78580ab9093864679e109b29", "video-classification", false),
        new("depth", "depth-anything/Depth-Anything-V2-Small-hf", "5426e4f0f36572d16453bbda7a8389317b1bef99", "depth-estimation", false),
        new("siglip", "google/siglip-base-patch16-224", "7fd15f0689c79d79e38b1c2e2e2370a7bf2761ed", "zero-shot-image-classification", true),
        new("xclip", "microsoft/xclip-base-patch32", "a2e27a78a2b5d802e894b8a1ef14f3a8ce490963", "zero-shot-video-classification", true),
        new("paraphrase", "sentence-transformers/paraphrase-MiniLM-L3-v2", "4ca70771034acceecb2e72475f72050fcdde4ddc", "sentence-similarity", false),
        new("reviews", "nlptown/bert-base-multilingual-uncased-sentiment", "8f6f4e3a8f70be4b65d3a4a8762b6d781cda240d", "text-classification", true),
        new("catsvit", "google/vit-base-patch16-224", "3f49326eb077187dfe1c2a2bb15fbd74e6ab91e3", "image-classification", false),
        new("minilm", "sentence-transformers/all-MiniLM-L6-v2", "1110a243fdf4706b3f48f1d95db1a4f5529b4d41", "sentence-similarity", false),
        new("vits", "kakao-enterprise/vits-ljs", "3bcb8321394f671bd948ebf0d086d694dda95464", "text-to-audio", true),
        new("wav2vec", "facebook/wav2vec2-base-960h", "22aad52d435eb6dbaf354bdad9b0da84ce7d6156", "automatic-speech-recognition", true),
        new("ast", "MIT/ast-finetuned-audioset-10-10-0.4593", "f826b80d28226b62986cc218e5cec390b1096902", "audio-classification", false),
        new("whisper", "openai/whisper-tiny", "169d4a4341b33bc18d8881c4b69c2e104e1cc0af", "automatic-speech-recognition", true),
        new("smolvlm", "HuggingFaceTB/SmolVLM-256M-Instruct", "d039ab0d4b9311b617e8ffec1d06c8464364aeb3", "image-text-to-text", false),
        new("blip", "Salesforce/blip-vqa-base", "787b3d35d57e49572baabd22884b3d5a05acf072", "visual-question-answering", false),
        new("vilt", "SergioAnaut/vilt-finetuned-fashion-vqa-1000", "f4306494e02a25e164e9694ed954881b977b7ad7", "visual-question-answering", true),
        new("layoutlm", "impira/layoutlm-document-qa", "beed3c4d02d86017ebca5bd0fdf210046b907aa6", "document-question-answering", false),
        new("clap", "laion/clap-htsat-fused", "365dea6ef167def6676140ed93bbc43f84dabb28", "zero-shot-audio-classification", true),
        new("parakeet", "FastFlowLM/Parakeet-TDT-0.6B-v2-NPU2", "222a14eb7705e76b3a3dddd060f1f190507e2c6a", "automatic-speech-recognition", false)
    ];

    [SupportedOSPlatform("windows")]
    internal async Task RealPipelinesAsync(string[] args)
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "compute", "InfiniteGPU.Pipelines", "InfiniteGPU.Pipelines.csproj")))
            repo = repo.Parent ?? throw new DirectoryNotFoundException("Run the test from a repository build.");
        string script = Path.Combine(repo.FullName, "artifacts", "api-test-azurite", "node_modules", "azurite",
            "dist", "src", "blob", "main.js");
        if (args.Length != 0 && args[0].EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            script = args[0];
            args = args[1..];
        }
        string? text = null;
        if (args is ["--corpus", var path, ..])
        {
            args = args[2..];
            using var corpus = JsonDocument.Parse(await File.ReadAllBytesAsync(path, _ct));
            text = Present(corpus.RootElement.GetProperty("inputs").GetProperty("text").GetString());
        }
        int repeats = 1;
        if (args is ["--bench", var repetitions, ..])
        {
            repeats = int.Parse(repetitions, CultureInfo.InvariantCulture);
            if (repeats < 1) throw new ArgumentOutOfRangeException(nameof(args));
            args = args[2..];
        }
        string[]? mediaCase = args is ["--media-cluster", _, _, _, ..] ? args[1..] : null;
        bool tensorBert = args is ["--tensor-bert"];
        using var tensorDecoder = args is ["--tensor-language"] ? new TensorCheckpoint(1) : null;
        // A local speech sample can exercise the upload and ASR paths independently of TTS.
        string[]? fixture = args is ["--fixture", _, _, _] or ["--fixture", _, "speech", _, _] or
            ["--fixture", _, "speech", _, _, _] ? args[1..] : null;
        if (mediaCase != null || fixture != null || tensorBert || tensorDecoder != null) args = ["--split"];
        var selected = args.ToHashSet(StringComparer.Ordinal);
        bool spare = selected.Remove("--spare");
        bool direct = selected.Remove("--p2p");
        bool fallback = selected.Remove("--p2p-fallback");
        bool longAudio = selected.Remove("--long-audio");
        bool split = selected.Remove("--split") || direct || fallback || longAudio || text != null || repeats > 1;
        if (selected.Except(RealModels.Select(m => m.Name)).Any())
            throw new ArgumentException("Expected --pipelines-real [azurite/main.js] [--corpus path.json] [--split] [--p2p|--p2p-fallback] [--spare] [--long-audio] " +
                string.Join(' ', RealModels.Select(m => $"[{m.Name}]")));
        bool onlySample = !selected.Contains("vits") && selected.Count > 0;
        if (selected.Overlaps(["whisper", "parakeet", "wav2vec", "ast", "clap"])) selected.Add("vits");
        var models = Path.Combine(repo.FullName, "artifacts", "hf", "models");
        Require(AppContainerWorker.PipelinesAvailable);
        await SeedAsync();
        await using var db = database.Open();
        Require(await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 5);
        await using var storage = await LocalStorage.StartAsync(script, _ct);
        await using var app = await StartHostAsync(new FakeGateway(), true, configure: cfg =>
        {
            var path = Path.Combine(repo.FullName, "backend", "InfiniteGPU.Backend", "appsettings.json");
            using var server = JsonDocument.Parse(File.ReadAllBytes(path), new() { CommentHandling = JsonCommentHandling.Skip });
            foreach (var name in new[] { "ActivationJoinMilliseconds", "ActivationNegotiationSeconds" })
                cfg["Dispatch:" + name] = server.RootElement.GetProperty("Dispatch").GetProperty(name).ToString();
            foreach (var field in server.RootElement.GetProperty("TaskLimits").GetProperty("Pipelines").EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var item in field.Value.EnumerateObject())
                        cfg[$"TaskLimits:Pipelines:{field.Name}:{item.Name}"] = item.Value.ToString();
                }
                else cfg[$"TaskLimits:Pipelines:{field.Name}"] = field.Value.ToString();
            }
            if (mediaCase != null || tensorDecoder != null)
            {
                // The in-memory host defaults to 32 generated tokens across the whole group.
                // Exercise real multi-window jobs against the configured server budget.
                var language = server.RootElement.GetProperty("TaskLimits").GetProperty("Language");
                cfg["TaskLimits:Language:MaxNewTokens"] = language.GetProperty("MaxNewTokens").ToString();
                cfg["TaskLimits:Language:ChunkTokens"] = server.RootElement.GetProperty("Language").GetProperty("ChunkTokens").ToString();
                cfg["TaskLimits:Language:MaxContext"] = "32768";
                cfg["TaskLimits:Language:FrameMiB"] = "8";
                cfg["TaskLimits:Language:MaxRelayMiB"] = "256";
                cfg["TaskLimits:Language:MaxHourlyRelayMiB"] = "1024";
                cfg["TaskLimits:Language:WorkSeconds"] = "1800";
                cfg["TaskLimits:Language:StartupSeconds"] = "900";
                cfg["TaskLimits:Language:ConnectSeconds"] = "120";
                cfg["TaskLimits:Language:IdleSeconds"] = "120";
                cfg["TaskLimits:Pipelines:PrefillChunkTokens"] = "32";
                if (mediaCase is [_, "text2text-generation", _, _, _, _, var window])
                    cfg["TaskLimits:Pipelines:MaxEmbeddingTokens"] = window;
            }
            if (Environment.GetEnvironmentVariable("INFINITEGPU_TEST_RUNTIME_MIB") is { } memory)
                cfg["TaskLimits:Pipelines:RuntimeMiB"] = memory;
            if (tensorBert)
            {
                cfg["TaskLimits:Pipelines:RuntimeMiB"] = "256";
                cfg["TaskLimits:Pipelines:MaxActivationMiB"] = "32";
                cfg["TaskLimits:Pipelines:MaxOutputMiB"] = "32";
            }
            if (Environment.GetEnvironmentVariable("INFINITEGPU_TEST_SPEECH_TILE") is { } tile)
                cfg["TaskLimits:Pipelines:SpeechFrameTile"] = tile;
            if (fixture is [_, "speech", _, _, ..])
            {
                cfg["TaskLimits:Pipelines:SpeechEncoderWindowSeconds"] = "2";
                cfg["TaskLimits:Pipelines:SpeechEncoderOverlapMs"] = "200";
            }
            cfg["TaskLimits:Pipelines:DiffusionImageWidth"] = "64";
            cfg["TaskLimits:Pipelines:DiffusionImageHeight"] = "64";
            cfg["TaskLimits:Pipelines:DiffusionVideoWidth"] = "96";
            cfg["TaskLimits:Pipelines:DiffusionVideoHeight"] = "64";
            cfg["TaskLimits:Pipelines:DiffusionVideoFrames"] = "9";
            cfg["TaskLimits:Pipelines:DiffusionSteps"] = "3";
            cfg["TaskLimits:Pipelines:DiffusionTextLength"] = "32";
            cfg["TaskLimits:Pipelines:DiffusionGuidance"] = "3";
            cfg["TaskLimits:Pipelines:DiffusionSeed"] = "1234";
        }, replace: services =>
        {
            services.RemoveAll<BlobServiceClient>();
            services.AddSingleton(storage.CreateClient());
            services.AddScoped<ModelCatalogReader>();
            services.RemoveAll<IModelCatalogReader>();
            services.AddScoped<IModelCatalogReader, OfflineCatalog>();
            if (mediaCase is [var source, "text-generation", ..])
            {
                services.RemoveAll<HubClient>();
                services.AddSingleton(_ => new HubClient(new RepositoryFixture(source)));
            }
            if (tensorDecoder != null)
            {
                services.RemoveAll<HubClient>();
                services.AddSingleton(_ => new HubClient(new RepositoryFixture(tensorDecoder.Directory)));
            }
        });
        try
        {
            using var http = HostClient(app);
            await using var worker = Socket(app, Provider, "real-pipelines");
            var api = new FileScenarios(http, storage.Port, app, worker, database.Sql, _ct)
            {
                DirectActivations = direct || fallback || tensorBert, DeclineLink = fallback, HasSpare = spare
            };
            if (tensorBert || tensorDecoder != null || mediaCase != null) api.PipelineProtocol = HardwareCapabilitiesDto.TensorProtocol;
            if (mediaCase != null || tensorDecoder != null)
                api.DecoderLimitMiB = int.TryParse(Environment.GetEnvironmentVariable("INFINITEGPU_MEDIA_WORKER_MIB"),
                    out int memory) ? memory : 768;
            if (mediaCase is [var optionalRoot, "text-generation", "--optional-image"])
            {
                api.DecoderLimitMiB = 4096;
                await api.ConnectAsync();
                await api.OptionalImageAsync(new DirectoryInfo(optionalRoot));
                return;
            }
            await api.ConnectAsync();
            if (tensorDecoder != null)
            {
                await api.TensorLanguageAsync(tensorDecoder.ModelBytes);
                return;
            }
            if (tensorBert)
            {
                await api.TensorBertAsync();
                return;
            }
            await using var second = Socket(app, EmptyWallet, "second-pipeline-device");
            if (split) await api.JoinSecondAsync(second);
            await using var third = Socket(app, Provider, "pipeline-spare-a");
            await using var fourth = Socket(app, EmptyWallet, "pipeline-spare-b");
            if (spare)
            {
                await api.JoinSpareAsync(third, Provider);
                await api.JoinSpareAsync(fourth, EmptyWallet);
            }
            if (mediaCase != null)
            {
                await api.MediaClusterAsync(mediaCase);
                return;
            }
            api.Repetitions = repeats;
            if (fixture is [string fixturePath, string example, string task, ..])
            {
                await api.FixtureAsync(new DirectoryInfo(fixturePath), example, task,
                    fixture.ElementAtOrDefault(3), fixture.ElementAtOrDefault(4));
                return;
            }
            byte[]? audio = null;
            foreach (var model in RealModels.Where(m => selected.Count == 0 || selected.Contains(m.Name)))
            {
                var (bundle, directory) = model.Read(models);
                Console.WriteLine($"Testing offline {model.Name} on {PipelineBundle.Runtime}.");
                var result = await api.RealModelAsync(model, bundle, directory, audio,
                    split && !(onlySample && model.Name == "vits"), text, longAudio);
                if (model.Name == "vits")
                {
                    audio = Present(result);
                    if (longAudio)
                    {
                        double duration = AudioFixture.Seconds(audio);
                        Require(duration > 30);
                        Console.WriteLine($"Testing the full {duration:F2}s speech recording.");
                    }
                }
            }
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private sealed partial class FileScenarios
    {
        private sealed record OfflineResult(JsonElement Result, ExecutionMetricsDto Metrics, long PeakBytes, long LimitBytes, byte[]? Binary, byte[][]? Windows = null);
        private sealed record OfflineOutput(string TensorName, string PayloadType,
            string? Payload = null, string? FileUrl = null, string? Format = null, string? Sha256 = null, long? Bytes = null);

        internal int Repetitions { get; set; }
        private HubConnection? _second;
        private HubClient? _fixtureHub;

        [SupportedOSPlatform("windows")]
        internal async Task FixtureAsync(DirectoryInfo directory, string example, string task, string? recording, string? language)
        {
            using var hub = new HubClient(new RepositoryFixture(directory.FullName));
            _fixtureHub = hub;
            var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct), new(), ct);
            var model = new Checkpoint(example, catalog.Repository, catalog.Revision, task, true);
            byte[]? audio = recording == null ? null : await File.ReadAllBytesAsync(recording, ct);
            await RealModelAsync(model, catalog, directory, audio, true, null, false, language);
        }

        internal Task JoinSpareAsync(HubConnection connection, string account) =>
            JoinAsync(connection, account, Jwt(app, account));

        internal Task JoinSecondAsync(HubConnection connection)
        {
            _second = connection;
            return JoinAsync(connection, EmptyWallet, Jwt(app, EmptyWallet));
        }

        private Task CapacityAsync(HubConnection connection, int availableMiB) => connection.InvokeAsync("ReportCapacity",
            new AvailableCapacityDto((long)availableMiB << 20, 0, 32 * GiB, 90, 40, 25), ct);

        [SupportedOSPlatform("windows")]
        internal async Task<byte[]?> RealModelAsync(Checkpoint model, PipelineBundle bundle,
            DirectoryInfo source, byte[]? audio, bool split, string? corpus, bool longAudio, string? language = null)
        {
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(model.Repository, model.Revision, bundle);
            var lookup = new { model = model.Repository, revision = model.Revision, source = "pipeline",
                pipeline = _fixtureHub == null ? null : model.Pipeline };
            var raw = await PostAsync(_general, "/v1/models/inspect", 200, lookup);
            var signature = Present(raw.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(signature.Pipeline == model.Pipeline && signature.Model == model.Repository &&
                signature.Revision == model.Revision && signature.Runtime == PipelineBundle.Runtime &&
                signature.ModelBytes == bundle.Bytes);
            bundle = bundle.ForTask(model.Pipeline, model.Pipeline == "automatic-speech-recognition" ? 256 : 16);
            var example = RealPipelineExamples.Example(model.Name, audio);
            if (language != null) example.Inputs["language"] = JsonSerializer.SerializeToElement(language);
            bool speech = model.Name == "vits";
            if (speech && longAudio) example.Inputs["text"] = JsonSerializer.SerializeToElement(AudioFixture.LongForm);
            byte[]? sample = null;
            if (speech && split)
            {
                sample = (await ExecuteAsync(model, bundle, source, signature, example, 1, 1)).Bytes;
                example.Inputs["text"] = JsonSerializer.SerializeToElement(corpus ??
                    string.Join(" ", Enumerable.Repeat("Here is a short test. We can work together.", 6)));
            }
            var reference = await ExecuteAsync(model, bundle, source, signature, example, 1, 1);
            if (split)
            {
                int count = Math.Min(3, Present(bundle.Network).Blocks);
                var distributed = await ExecuteAsync(model, bundle, source, signature, example, count, speech ? 2 : 1);
                CompareOutputs(model.Name, reference, distributed);
                if (Repetitions > 1)
                {
                    var baseline = new List<Trial>();
                    var partitioned = new List<Trial>();
                    for (int i = 0; i < Repetitions; i++)
                    {
                        // Alternate the order after warming SQL, storage, filesystem, and the worker executable.
                        var first = i % 2 == 0 ? 1 : count;
                        var second = first == 1 ? count : 1;
                        foreach (var size in new[] { first, second })
                        {
                            var run = await ExecuteAsync(model, bundle, source, signature, example,
                                size, speech && size > 1 ? 2 : 1);
                            CompareOutputs(model.Name, reference, run);
                            (size == 1 ? baseline : partitioned).Add(run.Timing);
                        }
                    }
                    ReportTrials(model.Name, baseline, partitioned);
                }
                if (model.Name == "minilm" && _fixtureHub == null && !HasSpare)
                {
                    // After the 80% safety factor neither PC fits the complete model. An equal cut
                    // fits only the larger PC. The smaller PC can run the remaining encoder layers.
                    try
                    {
                        await CapacityAsync(worker, 410);
                        await CapacityAsync(_second!, 385);
                        var automatic = await ExecuteAsync(model, bundle, source, signature, example, 2, 1, true);
                        Require(reference.Hash == automatic.Hash);
                        Console.WriteLine("PASS automatic split on unequal PC budgets, both providers used, full output retained.");
                    }
                    finally
                    {
                        // A second capacity report in the same 15-second window is intentionally ignored.
                        await RegisterProviderAsync(worker, Provider);
                        await RegisterProviderAsync(_second!, EmptyWallet);
                    }
                }
            }
            return sample ?? reference.Bytes;
        }

        [SupportedOSPlatform("windows")]
        private async Task<TrialResult> ExecuteAsync(Checkpoint model, PipelineBundle bundle,
            DirectoryInfo source, ModelSignature signature, (Dictionary<string, JsonElement> Inputs, string? Field, byte[]? Media) example,
            int stages, int passages, bool automatic = false)
        {
            int maxWindows = stages >= 3 && bundle.Network?.IndependentWindows(model.Pipeline) == true ? 2 : 1;
            var definition = new TemplateDefinition("pipeline", signature.Model, signature.Inputs, signature.Outputs,
                signature.Revision, signature.Pipeline,
                MaxNewTokens: signature.Pipeline == "automatic-speech-recognition" ? 256 : 16, WorkerCount: automatic ? 0 : passages,
                Partitioning: automatic || stages == 1 ? null : new PartitioningOptionsDto
                { Enabled = true, RequestedStageCount = stages, MicroBatchCount = Math.Max(passages, maxWindows) });
            string nameTag = $"{model.Name}-{Guid.NewGuid():N}";
            var template = model.Template ? await PublishAsync(nameTag, definition) : (Guid?)null;
            var route = template.HasValue ? $"/v1/templates/{template}" : "/v1";
            var key = model.Template ? _restricted : _general;
            var inputs = new Dictionary<string, JsonElement>(example.Inputs);
            var (field, media) = (example.Field, example.Media);
            Guid? uploadGroup = null;
            if (field != null)
            {
                var slot = new { field, extension = field == "image" ? "png" : field == "video" ? "mp4" :
                    FlacHeader.Recognized(Present(media)) ? "flac" : "wav" };
                var upload = model.Template
                    ? await PostAsync(key, route + "/inputs", 200, slot)
                    : await PostAsync(key, "/v1/uploads", 200, new { files = new[] { slot } });
                if (!model.Template) uploadGroup = upload.GetProperty("uploadGroup").GetGuid();
                var uploadId = await PutAsync(model.Template ? upload : upload.GetProperty("files")[0], Present(media));
                inputs[field] = JsonSerializer.SerializeToElement(new { uploadId });
            }
            Require(signature.Inputs.All(f => f.Optional || inputs.ContainsKey(f.Name)));
            Require(inputs.Keys.All(name => signature.Inputs.Any(f => f.Name == name)));

            var run = new ModelRun(inputs, Version: template.HasValue ? 1 : null);
            object Body() => model.Template ? run : new { definition, run, uploadGroup };
            if (model.Name == "speech" && stages == 1 && inputs.TryGetValue("language", out var selected))
            {
                inputs["language"] = JsonSerializer.SerializeToElement("not-a-declared-language");
                var invalid = await PostAsync(key, route + "/quotes", 422, Body());
                Require(invalid.GetProperty("error").GetString()?.Contains("language", StringComparison.OrdinalIgnoreCase) == true);
                inputs["language"] = selected;
                Console.WriteLine("PASS unsupported speech language rejected before scheduling.");
            }
            if (automatic)
            {
                sql.Reset();
                sql.CaptureSelectTag = "Dispatch.Offers";
            }
            var quote = await PostAsync(key, route + "/quotes", 200, Body());
            if (automatic)
            {
                Require(sql.Statements.Count(s => s.StartsWith("-- Dispatch.Offers", StringComparison.Ordinal)) == 1);
                await using var scope = app.Services.CreateAsyncScope();
                await sql.InspectPlanAsync("pipeline capacities", scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);
            }
            var ceiling = Amount(quote, "maximumUsd");
            Require(ceiling > 0 && !quote.GetProperty("transfersBilled").GetBoolean());
            run = run with { QuoteId = quote.GetProperty("quoteId").GetString(), MaxCostUsd = ceiling };
            var ticket = await PostAsync(key, route + "/runs", 202, Body(), nameTag);
            var id = ticket.GetProperty("taskId").GetGuid();
            if (automatic)
                Require(sql.Statements.Count(s => s.StartsWith("-- Dispatch.Offers", StringComparison.Ordinal)) == 2);
            sql.Reset();
            sql.CaptureSelectTag = "Dispatch.PassageResults";
            int transfersBefore = _directTransfers, uploadsBefore = _activationUploads;
            var executions = new List<CompletedStage>();
            var output = signature.Outputs.Single();
            var timer = Stopwatch.StartNew();
            double waiting = 0;
            for (int i = 0; i < stages; i++)
            {
                var ready = new List<Assignment>();
                int parallel = i > 0 && i < stages - 1 ? executions[0].Response.Windows?.Length ?? passages : passages;
                long waitingSince = Stopwatch.GetTimestamp();
                for (int j = 0; j < parallel; j++) ready.Add(await NextAsync(id));
                waiting += Stopwatch.GetElapsedTime(waitingSince).TotalSeconds;
                Require(ready.Select(x => x.Connection).Distinct().Count() == parallel);
                if (automatic)
                {
                    var assigned = ready.Single();
                    Require(assigned.Connection == (i == 0 ? worker : _second));
                    Require(assigned.Work.Subtask.ResourceRequirements!.RamBytes <= ((i == 0 ? 328L : 308L) << 20));
                    Require(!assigned.Work.Subtask.ParametersJson.Contains("preferences", StringComparison.OrdinalIgnoreCase));
                    Console.WriteLine($"Automatic stage {i + 1} needs {assigned.Work.Subtask.ResourceRequirements.RamBytes >> 20} MiB.");
                }
                var finished = await Task.WhenAll(ready.Select(assignment =>
                    RunStageAsync(assignment, model, bundle, source, media, inputs, field, stages, i, passages)));
                if (model.Name == "speech")
                    CheckSpeechTransfer(Present(bundle.Network), Present(media), ready[0].Work, finished);
                executions.AddRange(finished);
            }
            bool longSpeech = model.Name is "whisper" or "parakeet" or "wav2vec" &&
                media != null && AudioFixture.Seconds(media) > 30;
            if ((longSpeech || model.Name is "minilm" or "paraphrase" or "smolvideo" or "smolvideo2") && stages > 2)
                Require(executions[0].Response.Windows?.Length == 2 && executions.Count == stages + stages - 2);
            if (passages > 1)
                executions.Add(await RunStageAsync(await NextAsync(id), model, bundle, source, media, inputs,
                    field, stages, stages, passages));
            timer.Stop();
            sql.CaptureSelectTag = null;
            int windows = stages > 2 ? executions[0].Response.Windows?.Length ?? 1 : 1;
            int branches = windows > 1 ? windows : passages;
            var statements = sql.Statements;
            int releases = statements.Count(s => s.StartsWith("-- Dispatch.PipelineSuccessor", StringComparison.Ordinal));
            var joins = statements.Count(s => s.StartsWith("-- Dispatch.ActivationSplit", StringComparison.Ordinal));
            var counts = statements.Count(s => s.StartsWith("-- Dispatch.PassageCount", StringComparison.Ordinal));
            var scans = statements.Count(s => s.StartsWith("-- Dispatch.PassageResults", StringComparison.Ordinal));
            Console.WriteLine($"Activation SQL: {releases} stage lookups, {joins} grouped joins, {counts} counts, {scans} scans.");
            if (DirectActivations && stages > 1)
            {
                int received = _directTransfers - transfersBefore, stored = _activationUploads - uploadsBefore;
                int expected = executions.Where(e => e.Timing.Index < stages - 1)
                    .Sum(e => e.Response.Windows?.Length ?? 1);
                Console.WriteLine($"Activation delivery: {received} direct, {stored} blob, {expected} total.");
                Require(received + stored == expected);
                if (DeclineLink) Require(received == 0);
                else if (branches == 1 || HasSpare) Require(stored == 0);
                // With two parallel passages both PCs may still own a lease at every handoff.
                // A single producer splitting into multiple windows always has a free first peer.
                else if (passages == 1) Require(received > 0);
                if (windows > 1 && HasSpare) Require(joins == 1);
                int logical = executions.Count - 1 - joins * (windows - 1);
                Require(releases >= logical && releases <= logical + stored);
            }
            else Require(releases == executions.Count - 1 && joins == 0);
            // Without a spare receiver each asynchronous window can also make one early
            // attempt to join. A grouped handoff never reads previously stored reports.
            var expectedCounts = branches > 1 ? branches : 0;
            if (DirectActivations && windows > 1 && joins == 0)
                Require(counts >= expectedCounts && counts <= 2 * expectedCounts && scans is 1 or 2);
            else Require(counts == expectedCounts && scans == (branches > 1 && joins == 0 ? 1 : 0));
            if (scans > 0)
            {
                await using var scope = app.Services.CreateAsyncScope();
                await sql.InspectPlanAsync("joined pipeline windows", scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);
            }
            var response = executions[^1].Response;
            byte[]? bytes = response.Binary;
            var results = await ResultsAsync(key, id, 1);
            var value = results[0].GetProperty("outputs").GetProperty(output.Name);
            if (bytes != null)
            {
                var url = Local(value.GetProperty("url").GetString());
                var downloaded = await http.GetByteArrayAsync(url, ct);
                Require(downloaded.AsSpan().SequenceEqual(bytes));
                bytes = downloaded;
            }
            else
            {
                var expected = response.Result.GetProperty(output.Kind);
                Require(JsonElement.DeepEquals(expected, value));
                if (stages == 1) RealPipelineExamples.Verify(model.Name, value, response.Metrics, definition.MaxNewTokens, longSpeech);
            }
            var replay = await PostAsync(key, route + "/runs", 202, Body(), nameTag);
            Require(replay.GetProperty("taskId").GetGuid() == id);
            var receipt = await GetAsync(key, $"/v1/runs/{id}/receipt");
            var charged = Amount(receipt, "chargedUsd");
            var paid = Amount(receipt, "providerUsd");
            Require(charged > 0 && charged <= ceiling && paid > 0 && charged == paid + Amount(receipt, "feeUsd"));
            Require(Amount(receipt, "reservedUsd") == 0 && Amount(receipt, "maximumUsd") == ceiling &&
                receipt.GetProperty("lines").GetArrayLength() == executions.Count && !receipt.GetProperty("transfersBilled").GetBoolean());
            bool tokens = ModelRuns.UsesTokenPricing(model.Pipeline);
            Require(receipt.GetProperty("unit").GetString() == (tokens ? "token" : "item"));
            Require(receipt.GetProperty("profile").GetString() == (tokens ? "decoder-cpu" : "cpu"));
            foreach (var executed in executions)
            {
                var metrics = executed.Response.Metrics;
                var line = receipt.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("subtaskId").GetGuid() == executed.Id);
                Require(line.GetProperty("engine").GetString() == "cpu" && line.GetProperty("videoBytes").GetInt64() == 0);
                Require(line.GetProperty("inputUnits").GetInt32() == metrics.InputUnits &&
                    line.GetProperty("outputUnits").GetInt32() == metrics.OutputUnits);
                Require(line.GetProperty("ramBytes").GetInt64() == metrics.WorkingBytes);
                Require(Math.Abs(line.GetProperty("activeSeconds").GetDouble() - metrics.ComputeSeconds) < .000001);
            }
            Console.WriteLine(FormattableString.Invariant(
                $"PASS {model.Name} {(model.Template ? "template" : "direct")}, {output.Kind} output, {executions.Count} jobs, {timer.Elapsed.TotalSeconds:F2}s, active {executions.Sum(s => s.Response.Metrics.ComputeSeconds):F4}s, peak {executions.Max(s => s.Response.PeakBytes) >> 20}/{executions.Max(s => s.Response.LimitBytes) >> 20} MiB, charged {charged} USD, provider {paid} USD."));
            var timing = new Trial(timer.Elapsed.TotalSeconds, waiting, executions);
            return new(Digest(bytes ?? JsonSerializer.SerializeToUtf8Bytes(value)), bytes,
                bytes == null ? value : null, timing);
        }

        private sealed record CompletedStage(Guid Id, OfflineResult Response, StageTiming Timing);

        [SupportedOSPlatform("windows")]
        private async Task<CompletedStage> RunStageAsync(Assignment assignment, Checkpoint model, PipelineBundle bundle,
            DirectoryInfo source, byte[]? media, Dictionary<string, JsonElement> inputs, string? field, int stages,
            int index, int passages)
        {
            var work = assignment.Work;
            var timing = new StageTiming(assignment.Connection == worker ? 1 : 2, index);
            var job = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Subtask.ParametersJson, JsonSerializerOptions.Web));
            Require(job.Pipeline.Model == model.Repository && job.Pipeline.Revision == model.Revision &&
                job.Pipeline.Pipeline == model.Pipeline && job.Pipeline.Runtime == PipelineBundle.Runtime &&
                job.Pipeline.ModelBytes == bundle.Bytes && job.Pipeline.Outputs.Length == 1);
            if (index == stages) Require(job.Assembly?.Length == passages && job.Partition == null);
            else
            {
                Require((job.Partition?.Index ?? 0) == index && (job.Partition?.Stages.Length ?? 1) == stages);
                if (passages > 1) Require(job.Passage?.Count == passages);
                if (index == 0 && passages == 1)
                {
                    Require(inputs.Count == job.Inputs.Count);
                    foreach (var (name, inline) in inputs)
                        if (name != field) Require(JsonElement.DeepEquals(job.Inputs[name], inline));
                }
            }

            using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
            life.CancelAfter(TimeSpan.FromMinutes(10));
            var heartbeat = MaintainLeaseAsync(assignment.Connection, work, life.Token);
            OfflineResult response;
            try { response = await RunIsolatedAsync(job, work, source, bundle, media, assignment.Identity, timing, life.Token); }
            finally
            {
                await life.CancelAsync();
                await heartbeat;
            }
            long publishing = Stopwatch.GetTimestamp();
            var output = index + 1 < stages ? new ModelField("activation", "binary", "igpa") : job.Pipeline.Outputs.Single();
            if (DirectActivations && output.Format == "igpa")
            {
                await TransferActivationsAsync(assignment, response);
                timing.Publishing = Stopwatch.GetElapsedTime(publishing).TotalSeconds;
                return new(work.Subtask.Id, response, timing);
            }
            var published = new List<OfflineOutput>();
            if (response.Windows is { } parts)
            {
                Require(index == 0 && parts.Length > 1 && parts.Length <= job.Partition?.MaxWindows);
                for (int i = 0; i < parts.Length; i++)
                {
                    var target = output with { Name = PipelinePartition.OutputName(i, parts.Length) };
                    published.Add((await PublishOutputAsync(work, target, response.Result, parts[i], assignment.Identity)).Output);
                }
            }
            else published.Add((await PublishOutputAsync(work, output, response.Result, response.Binary, assignment.Identity,
                expectSilence: model.Name == "codes")).Output);
            await assignment.Connection.InvokeAsync("SubmitResult", new SubmitResultDto
            {
                SubtaskId = work.Subtask.Id, LeaseId = work.LeaseId, CompletedAtUtc = DateTimeOffset.UtcNow,
                Metrics = response.Metrics, Outputs = published.ToArray()
            }, ct);
            timing.Publishing = Stopwatch.GetElapsedTime(publishing).TotalSeconds;
            return new(work.Subtask.Id, response, timing);
        }

        private static decimal Amount(JsonElement value, string name) =>
            decimal.Parse(Present(value.GetProperty(name).GetString()), CultureInfo.InvariantCulture);

        private static async Task MaintainLeaseAsync(HubConnection connection, ExecutionRequestedDto work, CancellationToken stop)
        {
            using var interval = new PeriodicTimer(TimeSpan.FromSeconds(8));
            try
            {
                int progress = 20;
                while (await interval.WaitForNextTickAsync(stop))
                    await connection.InvokeAsync("ReportLeaseProgress", work.Subtask.Id, work.LeaseId,
                        Math.Min(85, ++progress), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        [SupportedOSPlatform("windows")]
        private async Task<OfflineResult> RunIsolatedAsync(PipelineParameters job, ExecutionRequestedDto work,
            DirectoryInfo source, PipelineBundle bundle, byte[]? media, string identity, StageTiming timing, CancellationToken stop)
        {
            var resources = Present(work.Subtask.ResourceRequirements);
            long ram = resources.RamBytes;
            Require(ram > 0 && resources.SafetyFactor is >= .50m and <= .80m);
            long memory = ram;
            long start = Stopwatch.GetTimestamp();
            using var sandbox = AppContainerWorker.StartPipeline(memory);
            timing.Launch = Stopwatch.GetElapsedTime(start).TotalSeconds;
            long staging = Stopwatch.GetTimestamp();
            using var kill = stop.Register(sandbox.Stop);
            var errors = sandbox.Error.CopyToAsync(Stream.Null, stop);
            var root = sandbox.TempDirectory;
            var target = Directory.CreateDirectory(Path.Combine(root, "model"));
            _incoming.TryRemove(work.Subtask.Id, out var incoming);
            async Task FetchAsync(PipelineActivation part, string file)
            {
                var transfer = Stopwatch.GetTimestamp();
                if (incoming != null &&
                    ArtifactReference.TryParse(part.FileUrl, out var address) &&
                    (await incoming).Remove(address.SubtaskId, out var received))
                {
                    Require(!DeclineLink && received.LongLength == part.Bytes && Digest(received) == part.Sha256);
                    await GetAsync(_owner, part.FileUrl, 403);
                    await File.WriteAllBytesAsync(Path.Combine(root, file), received, stop);
                    timing.ActivationBytes += part.Bytes;
                    timing.ReadInputs += Stopwatch.GetElapsedTime(transfer).TotalSeconds;
                    return;
                }
                await GetAsync(_outsider, part.FileUrl, 403);
                var grant = await GetAsync(identity, part.FileUrl);
                var data = await http.GetByteArrayAsync(Local(grant.GetProperty("downloadUrl").GetString()), stop);
                Require(data.LongLength == part.Bytes && Digest(data) == part.Sha256);
                await File.WriteAllBytesAsync(Path.Combine(root, file), data, stop);
                timing.ActivationBytes += data.LongLength;
                timing.ReadInputs += Stopwatch.GetElapsedTime(transfer).TotalSeconds;
            }
            if (job.Assembly is { } parts)
            {
                for (int i = 0; i < parts.Length; i++) await FetchAsync(parts[i], $"input.{i}.wav");
            }
            else if (job.Partition is { } partition)
            {
                var stage = partition.Stages[partition.Index];
                Require(stage.MemoryBytes == ram);
                var network = Present(bundle.Network);
                var layers = new LayerRange(stage.First, stage.Count)
                {
                    Section = stage.Tensor is { } t ? new TensorSection(t.Attention, t.First, t.Count, t.Total) : null
                };
                if (_fixtureHub == null)
                {
                    var archive = new SafeTensorArchive(source.FullName);
                    LocalCheckpoint.Materialize(archive, network, layers, source.FullName, target.FullName);
                }
                else await _fixtureHub.MaterializeAsync(bundle, layers, new(), target.FullName, stop);
                var selected = new SafeTensorArchive(target.FullName);
                Require(selected.Tensors.All(t => network.Includes(t.Name, layers)));
                if (partition.Join is { } joined)
                {
                    Require(partition.Index == partition.Stages.Length - 1 && joined.Length == 2);
                    for (int i = 0; i < joined.Length; i++) await FetchAsync(joined[i], $"input.{i}.activation");
                }
                else if (partition.Input is { } input) await FetchAsync(input, "input.activation");
                if (incoming != null) Require((await incoming).Count == 0);
            }
            else if (_fixtureHub != null)
                await _fixtureHub.MaterializeAsync(bundle, new(0, Present(bundle.Network).Blocks), new(), target.FullName, stop);
            else
            {
                foreach (var file in bundle.Files)
                {
                    stop.ThrowIfCancellationRequested();
                    if (file.Content != null) continue;
                    var local = new FileInfo(Path.Combine(source.FullName, file.Name));
                    Require((local.Attributes & FileAttributes.ReparsePoint) == 0 && local.Length == file.Bytes);
                    local.CopyTo(Path.Combine(target.FullName, file.Name));
                }
            }
            if (job.Assembly == null && _fixtureHub == null)
                foreach (var file in bundle.Files.Where(f => f.Content != null))
                    await File.WriteAllBytesAsync(Path.Combine(target.FullName, file.Name), file.Content!, stop);
            if (job.Partition?.Input == null && job.Partition?.Join == null && job.Assembly == null)
            foreach (var field in job.Pipeline.Inputs.Where(f => f.Kind is "image" or "audio" || f.Name == "video"))
            {
                if (field.Optional && !job.Inputs.ContainsKey(field.Name)) continue;
                var reference = Present(job.Inputs[field.Name].GetString());
                Require(ArtifactReference.TryParse(reference, out var file) && file.FileType == TaskUploadFileType.Input &&
                    file.InputName == field.Name);
                await GetAsync(_outsider, reference, 403);
                var access = await GetAsync(identity, reference);
                var input = await http.GetByteArrayAsync(Local(access.GetProperty("downloadUrl").GetString()), stop);
                Require(input.Length <= field.MaxBytes && input.AsSpan().SequenceEqual(Present(media)));
                await File.WriteAllBytesAsync(Path.Combine(root, "input." + field.Name), input, stop);
                job.Inputs[field.Name] = JsonSerializer.SerializeToElement(true);
            }
            timing.CheckpointBytes = target.EnumerateFiles("*.safetensors").Sum(f => f.Length);
            timing.Staging = Stopwatch.GetElapsedTime(staging).TotalSeconds - timing.ReadInputs;
            var body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                threads = Math.Min(2, Environment.ProcessorCount), parameters = job
            }, JsonSerializerOptions.Web);
            Require(body.Length < 4 << 20);
            var started = Stopwatch.GetTimestamp();
            await sandbox.Input.WriteAsync(body, stop);
            await sandbox.Input.WriteAsync("\n"u8.ToArray(), stop);
            await sandbox.Input.FlushAsync(stop);
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (await sandbox.Output.ReadAsync(chunk, stop) is int length && length > 0)
            {
                Require(buffer.Length + length <= (46 << 20) + 2);
                buffer.Write(chunk, 0, length);
            }
            await sandbox.Process.WaitForExitAsync(stop);
            await errors;
            if (sandbox.Process.ExitCode != 0 || buffer.Length == 0)
            {
                var category = FailureCategory(buffer);
                throw new InvalidDataException($"Offline {bundle.Architecture} failed with {category}, exit {sandbox.Process.ExitCode:X8}, peak {sandbox.PeakBytes >> 20} MiB of {memory >> 20} MiB.");
            }
            var response = JsonSerializer.Deserialize<JsonElement>(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
            Require(response.GetProperty("ok").GetBoolean());
            var active = response.GetProperty("seconds").GetDouble();
            Require(double.IsFinite(active) && active > 0 && active <= Stopwatch.GetElapsedTime(started).TotalSeconds);
            timing.Ipc = Stopwatch.GetElapsedTime(started).TotalSeconds - active;
            var peak = sandbox.PeakBytes;
            Require(peak > 0 && peak <= memory);
            Console.WriteLine($"Stage peak {peak >> 20}/{memory >> 20} MiB in {active:F2}s.");
            var working = peak;
            var metrics = new ExecutionMetricsDto
            {
                Device = "cpu", ComputeSeconds = active, DurationSeconds = active,
                MemoryGBytes = working / (double)GiB, WorkingBytes = working,
                InputUnits = response.TryGetProperty("inputUnits", out var inputUnits) ? inputUnits.GetInt32() : 0,
                OutputUnits = response.TryGetProperty("outputUnits", out var outputUnits) ? outputUnits.GetInt32() : 0
            };
            if (bundle.Tag == "image-text-to-text" && job.Partition == null)
                Require(metrics.InputUnits > 0 && metrics.OutputUnits > 0 && metrics.OutputUnits <= job.Pipeline.MaxNewTokens);
            if (response.TryGetProperty("windows", out var windows) && windows.GetInt32() > 1)
            {
                var files = new byte[windows.GetInt32()][];
                for (int i = 0; i < files.Length; i++)
                    files[i] = await File.ReadAllBytesAsync(Path.Combine(root, $"result.{i}.bin"), stop);
                return new OfflineResult(response, metrics, peak, memory, null, files);
            }
            string output = Path.Combine(root, "result.bin");
            return new OfflineResult(response, metrics, peak, memory, File.Exists(output) ? await File.ReadAllBytesAsync(output, stop) : null);
        }

        // Never forward an exception message, worker stderr, input or arbitrary model output.
        private static string FailureCategory(MemoryStream output)
        {
            if (output.Length is < 2 or > 256) return "NoDiagnostic";
            try
            {
                using var data = JsonDocument.Parse(output.GetBuffer().AsMemory(0, (int)output.Length));
                if (data.RootElement.ValueKind == JsonValueKind.Object &&
                    data.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                    error.GetString() is { } category && category is "unsupported_model" or "memory_budget" or
                        "invalid_pipeline_input" or "pipeline_io" or "pipeline_inference")
                    return category;
            }
            catch (JsonException) { }
            return "OtherFailure";
        }

        private async Task<(OfflineOutput Output, byte[]? Bytes)> PublishOutputAsync(
            ExecutionRequestedDto work, ModelField field, JsonElement result, byte[]? binary, string identity,
            bool expectSilence = false)
        {
            if (field.Kind == "text")
                return (new OfflineOutput(field.Name, "Text", Present(result.GetProperty("text").GetString())), null);
            if (field.Kind == "json")
                return (new OfflineOutput(field.Name, "Json", result.GetProperty("json").GetRawText()), null);
            var format = Present(field.Format);
            Require(result.GetProperty("format").GetString() == format);
            var bytes = Present(binary);
            if (format == "wav")
            {
                Require(bytes.Length > (expectSilence ? 44 : 2048) && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                    bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8));
                Require(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)) is >= 8000 and <= 96000);
                Require(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(40)) == bytes.Length - 44);
                Require((bytes.AsSpan(44).IndexOfAnyExcept((byte)0) < 0) == expectSilence);
            }
            else if (format == "mp4")
                Require(bytes.Length > 64 && bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8));
            else if (format == "png")
                Require(bytes.Length > 32 && bytes.AsSpan(1, 3).SequenceEqual("PNG"u8));
            else Require(format == "igpa" && bytes.Length > 16);
            var address = new ArtifactAddress(work.Subtask.TaskId, work.Subtask.Id, TaskUploadFileType.Output, field.Name, format);
            var reference = await UploadAsync(identity, address, bytes);
            return (new OfflineOutput(field.Name, "Binary", FileUrl: reference, Format: format, Sha256: Digest(bytes), Bytes: bytes.Length), bytes);
        }
    }
}
#endif
