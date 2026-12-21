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
                    ? ProcessBudget.LimitWindowsWorker(options.MemoryCeilingMiB * 1048576L) : null;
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
        var directory = configuration["model"] ?? throw new ArgumentException("A local model directory is required.");
        var cfg = DecoderConfig.Read(directory);
        var source = new SafeTensorArchive(directory);
        using var tokenizer = new DecoderTokenizer(directory);
        string text = configuration["prompt"] ?? "Water freezes at zero degrees";
        int[] ids = tokenizer.Encode(text);
        int processes = configuration.GetValue("processes", 0);
        int n = processes > 0 ? processes : configuration.GetValue("stages", 1);
        if (processes < 0 || n < 1 || n > Math.Min(cfg.NumHiddenLayers, 256))
            throw new ArgumentOutOfRangeException(nameof(processes));
        if (options.ProjectionDevice == "directx" && options.DirectXMiB < processes)
            throw new InvalidOperationException("The selected GPU budget is too small to divide among these workers.");
        int count = configuration.GetValue("tokens", 5);
        var job = new Workload(Math.Min(options.ContextTokens, cfg.MaxPositionEmbeddings),
            Math.Min(options.PrefillChunkTokens, cfg.MaxPositionEmbeddings), options.MaxInflight,
            mode == "train" || configuration["resume"] != null ? configuration.GetValue("rank", 4) : 0,
            WeightBytes: configuration.GetValue("weightBytes", 4),
            ReturnToEmbedding: cfg.TieWordEmbeddings && configuration.GetValue("reuseHead", true));
        long memory = options.MemoryCeilingMiB * 1048576L;
        var devices = Enumerable.Range(0, n).Select(i => new WorkerOffer($"local-{i}", memory, 1e10, 1e9, 0)).ToArray();
        var plan = PipelinePlanner.Plan(cfg.Shape, job, devices, n);
        long stageBytes = plan.Stages.Sum(x => x.PeakBytes);
        if (stageBytes > memory && processes == 0)
            throw new InvalidOperationException("The selected in-process test exceeds the total memory budget.");
        await using var pool = processes == 0 ? null : await ProcessPool.StartAsync(configuration, options, processes, ct);
        if (pool == null) torch.set_num_threads(options.Threads);
        using var accelerator = pool == null ? ProjectionRuntime.Open(options, cfg, job, stageBytes) : null;
        var stages = new List<IDecoderStage>();
        try
        {
            if (pool is null)
            {
                var device = options.ProjectionDevice == "cuda" ? torch.CUDA : torch.CPU;
                foreach (var placement in plan.Stages)
                    stages.Add(new DecoderStage(new(cfg, job, placement.Layers), source, memory, device, ct, accelerator?.Device));
            }
            else
            {
                var catalog = await WeightCatalog.BuildAsync(source, cfg.Shape, ct);
                stages.AddRange(await pool.LoadAsync(cfg, job, plan, catalog, ct));
            }
        }
        catch
        {
            foreach (var stage in stages) await stage.DisposeAsync();
            throw;
        }

        await using var pipeline = new DecoderPipeline(stages);
        if (configuration["resume"] is { } checkpoint)
        {
            var snapshot = await AdapterFiles.ReadAsync(checkpoint, cfg, job, plan, memory, configuration["origin"], ct);
            await pipeline.RestoreAsync(snapshot, ct);
            Write(new { restored = snapshot.Version, stages = snapshot.Stages.Count });
        }
        Write(new { mode, startupMs = startup.Elapsed.TotalMilliseconds, tokens = ids, plan.Stages });
        if (mode == "train")
        {
            int steps = configuration.GetValue("steps", 5);
            double learningRate = configuration.GetValue("learningRate", 0.05);
            var baseline = await pipeline.SnapshotAsync(ct);
            for (int step = 0; step < steps; step++)
            {
                var timer = Stopwatch.StartNew();
                var report = await pipeline.TrainStepAsync(ids, learningRate, 1, ct);
                Write(new { step = report, ms = timer.Elapsed.TotalMilliseconds });
            }
            var saved = await pipeline.SnapshotAsync(ct);
            if (configuration["checkpoint"] is { } path)
                await AdapterFiles.SaveAsync(path, cfg, job, plan, saved, ct, configuration["origin"]);
            if (configuration.GetValue("checkRestore", false))
            {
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
    public void Validate()
    {
        if (MemoryCeilingMiB is < 128 or > 1048576 || ContextTokens is < 1 or > 16777216 ||
            ProjectionDevice is not ("cpu" or "auto" or "directx" or "cuda") || DirectXMiB is < 1 or > 131072 ||
            PrefillChunkTokens < 1 || PrefillChunkTokens > ContextTokens || Threads is < 1 or > 1024 ||
            MaxInflight is < 1 or > 256 || WeightCacheMiB is < 1 or > 4194304 || MaxFrameMiB is < 1 or > 256 ||
            ChunkKiB < 4 || ChunkKiB > MaxFrameMiB * 1024 ||
            OperationTimeoutSeconds is < 1 or > 3600 || ConnectTimeoutSeconds is < 1 or > 300)
            throw new InvalidOperationException("Invalid Compute configuration.");
    }
}
