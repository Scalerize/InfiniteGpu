using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Transformer;
using TorchSharp;

namespace InfiniteGPU.Node;

public static class NodeApplication
{
    internal static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web);
    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--pipeline" or "--decoder" or "--tokenizer"])
        {
            if (!OperatingSystem.IsWindows()) return 1;
            try
            {
                Desktop.Services.AppContainerToken.RequireCurrent();
                long memory = Desktop.Services.WindowsWorkerJob.ReadCurrentLimit();
                if (args[0] == "--tokenizer") return TokenRenderer.Run();
                return args[0] == "--pipeline"
                    ? await Pipelines.PipelineRunner.ServeAsync(CancellationToken.None,
                        (adapter, workspace, width, ct) => ProjectionRuntime.OpenPipeline(adapter, memory, workspace, width, ct))
                    : await DecoderWorker.RunAsync(memory, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Isolated worker failed ({ex.GetType().Name}).");
                return 1;
            }
        }
        if (args.Length == 0 || args[0] == "--help")
        {
            Console.WriteLine("InfiniteGPU.Node infer|train --model folder --stages 2 --prompt \"Water freezes at zero degrees\"");
            Console.WriteLine("Optional: --device cpu|auto|directx|cuda --Compute:DirectXMiB 1024 --Compute:DirectXLuid 123");
            return 0;
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            var configuration = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false).AddEnvironmentVariables("INFINITEGPU_")
                .AddCommandLine(args[1..]).Build();
            var options = configuration.GetRequiredSection("Compute").Get<ComputeOptions>()!;
            if (configuration["device"] is { } device) options.ProjectionDevice = device;
            options.Validate();
            if (args[0] == "join") return await WorkerHost.JoinAsync(configuration, options, cts.Token);
            if (args[0] == "participate")
            {
                if (options.ProjectionDevice == "cuda")
                    throw new NotSupportedException("The bundled marketplace worker uses CPU or DirectX projections.");
                using var budget = OperatingSystem.IsWindows()
                    ? Desktop.Services.WindowsWorkerJob.LimitCurrentProcess(options.MemoryCeilingMiB * 1048576L) : null;
                using var parent = configuration.GetValue<int?>("parent") is { } id ? Process.GetProcessById(id) : null;
                if (parent != null)
                {
                    parent.Exited += (_, _) => cts.Cancel();
                    parent.EnableRaisingEvents = true;
                    if (parent.HasExited) return 130;
                }
                return await ClusterParticipant.RunAsync(configuration, options, cts.Token);
            }
            return await RunLocalAsync(args[0], configuration, options, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return 130; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Node operation failed ({ex.GetType().Name}).");
            if (Environment.GetEnvironmentVariable("INFINITEGPU_LOCAL_DEBUG") == "1")
                Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task<int> RunLocalAsync(string mode, IConfiguration configuration, ComputeOptions options, CancellationToken ct)
    {
        if (mode is not ("train" or "infer")) throw new ArgumentException("Expected train or infer.");
        var startup = Stopwatch.StartNew();
        var modelPath = configuration["model"] ?? throw new ArgumentException("A local checkpoint is required.");
        long memory = (long)options.MemoryCeilingMiB << 20;
        using var localModel = await LocalCheckpoint.OpenAsync(modelPath, memory, ct);
        var directory = localModel.TokenizerDirectory;
        var cfg = localModel.Config;
        var source = localModel.Weights;
        WeightCatalog? catalog = null;
        string? baseHash = null;
        string text = configuration["prompt"] ?? "Water freezes at zero degrees";
        int processes = configuration.GetValue("processes", 0);
        int n = processes > 0 ? processes : configuration.GetValue("stages", 1);
        if (processes < 0 || n < 1 || n > Math.Min(cfg.NumHiddenLayers, 256))
            throw new ArgumentOutOfRangeException(nameof(processes));
        if (options.ProjectionDevice == "directx" && options.DirectXMiB < n)
            throw new InvalidOperationException("The selected GPU budget is too small to divide among these workers.");
        int count = configuration.GetValue("tokens", 5);
        var job = new Workload(Math.Min(options.ContextTokens, cfg.MaxPositionEmbeddings),
            Math.Min(options.PrefillChunkTokens, cfg.MaxPositionEmbeddings), options.MaxInflight,
            mode == "train" || configuration["resume"] != null ? configuration.GetValue("rank", 4) : 0,
            WeightBytes: configuration.GetValue("weightBytes", 4), Frames: mode == "infer" ? count : 1,
            InferenceOnly: mode != "train",
            ReturnToEmbedding: cfg.TieWordEmbeddings && configuration.GetValue("reuseHead", true))
            .WithTokenizer(new FileInfo(Path.Combine(directory, "tokenizer.json")).Length,
                configuration.GetValue("Compute:VocabularyExpansion", 16));
        var devices = Enumerable.Range(0, n).Select(i => new WorkerOffer($"local-{i}", memory, 1e10, 1e9, 0,
            CacheLimitBytes: (long)options.WeightCacheMiB << 20)).ToArray();
        var fit = PipelinePlanner.Fit(cfg.Shape, job with { SourceWeightBytes = cfg.SourceWeightBytes }, devices, n,
            new PlacementOptions { SharedMemoryBytes = processes == 0 ? memory : 0 }, false, ct);
        var plan = fit.Placement ?? throw new InvalidOperationException("Insufficient memory or disk for this model.");
        job = fit.Workload;
        long stageBytes = plan.Stages.Sum(x => x.PeakBytes);
        if (stageBytes > memory && processes == 0)
            throw new InvalidOperationException("The selected local stages exceed the total memory budget.");
        var planned = startup.Elapsed;
        await using var pool = processes == 0 ? null : await ProcessPool.StartAsync(configuration, options, processes, ct, directory);
        var paired = startup.Elapsed;
        // Only the offline, local-file benchmark is portable. All Windows jobs use the packaged AppContainer.
        using var portableTokenizer = OperatingSystem.IsWindows() ? null :
            new DecoderTokenizer(directory, bos: job.Training ? null : cfg.Gated?.BosTokenId);
        IDecoderTokenizer? tokenizer = portableTokenizer;
        if (!OperatingSystem.IsWindows() && pool == null) torch.set_num_threads(options.Threads);
        using var accelerator = !OperatingSystem.IsWindows() && pool == null ? ProjectionRuntime.Open(options, cfg, job, stageBytes, ct) : null;
        var tokenizerReady = startup.Elapsed;
        TimeSpan indexing = default;
        var stages = new List<IDecoderStage>();
        List<(DecoderSession Worker, long Loaded)>? reports = null;
        int restored = 0;
        try
        {
            if (configuration["resume"] != null || mode == "train" && configuration["checkpoint"] != null)
            {
                catalog = await WeightCatalog.BuildAsync(source, cfg.Shape, ct);
                baseHash = catalog.BaseSha256();
            }
            if (pool == null && OperatingSystem.IsWindows())
            {
                options.DirectXMiB = Math.Max(1, options.DirectXMiB / n);
                foreach (var placement in plan.Stages)
                {
                    var session = await DecoderSession.StartAsync(options, new(cfg, job, placement.Layers), source, ct,
                        placement.Layers.Start == 0 ? directory : null);
                    stages.Add(session.OwnedStage());
                    if (configuration.GetValue("reportMemory", false))
                        (reports ??= []).Add((session, session.PeakBytes));
                    tokenizer ??= session.Tokenizer;
                }
            }
            else if (pool is null)
            {
                var device = options.ProjectionDevice == "cuda" ? torch.CUDA : torch.CPU;
                foreach (var placement in plan.Stages)
                    stages.Add(new DecoderStage(new(cfg, job, placement.Layers), source, memory, device, ct, accelerator?.Device));
            }
            else
            {
                var started = startup.Elapsed;
                catalog ??= await WeightCatalog.BuildAsync(source, cfg.Shape, ct);
                indexing = startup.Elapsed - started;
                stages.AddRange(await pool.LoadAsync(cfg, job, plan, catalog, ct));
                tokenizer = pool.Tokenizer;
            }
            if (configuration["resume"] is { } checkpoint)
            {
                restored = await AdapterFiles.RestoreAsync(checkpoint, cfg, job, stages, memory, configuration["origin"], baseHash!, ct);
                Write(new { restored, stages = stages.Count });
            }
        }
        catch
        {
            foreach (var stage in stages) await stage.DisposeAsync();
            throw;
        }

        var loaded = startup.Elapsed;
        await using var pipeline = new DecoderPipeline(stages, restored);
        if (tokenizer == null) throw new InvalidDataException("A tokenizer is required for local prompts.");
        int[] ids = tokenizer.Encode(text);
        var ready = startup.Elapsed;
        Write(new
        {
            mode, startupMs = ready.TotalMilliseconds,
            startupPartsMs = new
            {
                planning = planned.TotalMilliseconds, pairing = (paired - planned).TotalMilliseconds,
                tokenizer = (tokenizerReady - paired).TotalMilliseconds, index = indexing.TotalMilliseconds,
                loading = (loaded - tokenizerReady - indexing).TotalMilliseconds, prompt = (ready - loaded).TotalMilliseconds
            },
            tokens = ids, job.StreamWeights, job.ChunkTokens, job.ContextTokens, job.AttentionPageTokens,
            job.CheckpointActivations, job.ResidentProjections,
            checkpointLayers = plan.Stages.Select(p => PipelinePlanner.CheckpointLayers(cfg.Shape, job, p.Layers)),
            attentionFileBytes = plan.Stages.Select(p => PipelinePlanner.AttentionFileBytes(cfg.Shape, job, p.Layers)),
            plan.Stages
        });
        if (mode == "train")
        {
            int steps = configuration.GetValue("steps", 5);
            double learningRate = configuration.GetValue("learningRate", 0.05);
            var baseline = configuration.GetValue("checkRestore", false) ? await pipeline.SnapshotAsync(ct) : null;
            for (int step = 0; step < steps; step++)
            {
                var timer = Stopwatch.StartNew();
                var report = await pipeline.TrainStepAsync(ids, learningRate, 1, ct);
                Write(new { step = report, ms = timer.Elapsed.TotalMilliseconds });
            }
            if (configuration["checkpoint"] is { } path)
                await AdapterFiles.SaveAsync(path, cfg, job, stages, pipeline.Version, configuration["origin"], baseHash!, ct);
            if (baseline != null)
            {
                var saved = await pipeline.SnapshotAsync(ct);
                await pipeline.RestoreAsync(baseline, ct);
                var repeated = await pipeline.TrainStepAsync(ids, learningRate, 1, ct);
                Write(new { repeated });
                await pipeline.RestoreAsync(saved, ct);
            }
        }

        foreach (var input in configuration.GetSection("prompts").Get<string[]>() ?? [text])
        {
            var generated = new List<int>();
            var scores = new List<float>();
            var durations = new List<double>();
            var prompt = tokenizer.Encode(input);
            var clock = Stopwatch.StartNew();
            await foreach (var item in pipeline.GenerateAsync(prompt, count, ct))
            {
                durations.Add(clock.Elapsed.TotalMilliseconds);
                clock.Restart();
                generated.Add(item.Id);
                scores.Add(item.Score);
            }
            Write(new { generated, scores, text = tokenizer.Decode(generated), ms = durations,
                rssMiB = Environment.WorkingSet / 1048576 });
        }
        if (accelerator != null) Write(new { accelerator = accelerator.Usage });
        if (OperatingSystem.IsWindows() && reports != null)
            foreach (var (worker, initial) in reports) worker.ReportMemory(initial);
        return 0;
    }

    internal static void Write<T>(T response) => Console.WriteLine(JsonSerializer.Serialize(response, Protocol));
}

public sealed class ComputeOptions
{
    public int MemoryCeilingMiB { get; set; }
    public int ContextTokens { get; set; }
    public int PrefillChunkTokens { get; set; }
    public int Threads { get; set; }
    public string ProjectionDevice { get; set; } = "cpu";
    public int DirectXMiB { get; set; } = 1024;
    public long? DirectXLuid { get; set; }
    public int MaxInflight { get; set; }
    public int WeightCacheMiB { get; set; }
    public int MaxFrameMiB { get; set; }
    public int ChunkKiB { get; set; }
    public int FrameLimit => checked(MaxFrameMiB * 1048576);
    public int ChunkBytes => checked(ChunkKiB * 1024);
    public int OperationTimeoutSeconds { get; set; }
    public int ConnectTimeoutSeconds { get; set; }
    public string StorageHost { get; set; } = string.Empty;
    public bool DirectConnections { get; set; }
    public string[] StunServers { get; set; } = [];
    public int NegotiationSeconds { get; set; }
    internal ComputeOptions ForPeer(int count)
    {
        var peer = (ComputeOptions)MemberwiseClone();
        peer.DirectXMiB = Math.Max(1, DirectXMiB / count);
        return peer;
    }

    public void Validate()
    {
        if (MemoryCeilingMiB < 128 || ContextTokens is < 1 or > 16777216 ||
            ProjectionDevice is not ("cpu" or "auto" or "directx" or "cuda") || DirectXMiB < 1 ||
            PrefillChunkTokens < 1 || PrefillChunkTokens > ContextTokens || Threads is < 1 or > 1024 ||
            MaxInflight is < 1 or > 256 || WeightCacheMiB < 1 || MaxFrameMiB is < 1 or > 256 ||
            ChunkKiB < 4 || ChunkKiB > MaxFrameMiB * 1024 ||
            OperationTimeoutSeconds is < 1 or > 3600 || ConnectTimeoutSeconds is < 1 or > 300)
            throw new InvalidOperationException("Invalid Compute configuration.");
    }
}
