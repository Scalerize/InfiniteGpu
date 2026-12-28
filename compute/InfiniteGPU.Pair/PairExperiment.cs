using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Peer;
using TorchSharp;

namespace InfiniteGPU.Pair;

internal sealed record PairSettings(string[] StunServers, int CpuThreads, int MemoryMiB, int CacheMiB, int InviteMinutes,
    int IdleSeconds, string? Scenario = null);

/// <summary>Fixed, bounded experiment. No credentials, payments, remote URLs, model code or arbitrary files from peers.</summary>
internal static class PairExperiment
{
    private const string Model = "HuggingFaceTB/SmolLM2-135M";
    private const string Pin = "93efa2f097d58c2a74874c7e644dbc9b0cee75a2";
    private const string Prompt = "Water freezes at zero degrees";
    private const int Steps = 4;
    private const int FrameLimit = 1024 * 1024;

    private sealed record Metrics(int Version, int Positions, int Calls, double? FirstLoss = null,
        double? FinalLoss = null, string? Prediction = null, double? MillisecondsPerToken = null,
        double? TrainingSeconds = null);

    // Same sequence, weights, precision, adapter seed, chunk sizes and timer boundaries as the two-host run.
    // Each invocation starts a fresh process. This reference mode does not contact the hub or the STUN service.
    private static async Task<int> BaselineAsync(string directory, int threads, long memory, CancellationToken ct)
    {
        if (threads is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(threads));
        torch.set_num_threads(threads);
        var config = DecoderConfig.Read(directory);
        if (config.NumHiddenLayers != 30 || config.HiddenSize != 576 || !config.TieWordEmbeddings)
            throw new InvalidDataException("Expected SmolLM2 135M.");
        using var tokenizer = new DecoderTokenizer(directory);
        var stage = new StageDefinition(config, TestWorkload(), new LayerRange(0, 30));
        var native = new DecoderStage(stage, new SafeTensorArchive(directory), memory, torch.CPU, ct);
        await using var pipeline = new DecoderPipeline([native]);
        var watch = Stopwatch.StartNew();
        var report = await MeasureAsync(pipeline, tokenizer, ct);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            threads, elapsedSeconds = watch.Elapsed.TotalSeconds, peakMemory = Process.GetCurrentProcess().PeakWorkingSet64,
            report
        }, JsonSerializerOptions.Web));
        return 0;
    }

    private static Workload TestWorkload() =>
        new(128, 48, 2, AdapterRank: 4, ReturnToEmbedding: true, SourceWeightBytes: 2);

    internal static async Task<int> RunAsync(string[] args, PairSettings settings, CancellationToken ct)
    {
        if (settings.Scenario is "Qwen14B" or "Qwen14BCached" or "Qwen14BCachedAmd" || args.Contains("--qwen") || args.Contains("--pilot"))
            return await QwenExperiment.RunAsync(args, settings, ct);
        if (settings.MemoryMiB is < 512 or > 2048 || settings.CacheMiB is < 256 or > 2048 ||
            settings.CpuThreads is < 1 or > 4 || settings.InviteMinutes is < 1 or > 30 ||
            settings.IdleSeconds is < 15 or > 300)
            throw new InvalidDataException("Invalid pair settings.");
        if (Option(args, "--baseline") is { } source)
            return await BaselineAsync(source, int.TryParse(Option(args, "--threads"), out int threads)
                ? threads : settings.CpuThreads, Math.Min(2048, 2 * settings.MemoryMiB) * 1048576L, ct);
        bool leader = args.Contains("--lead");
        bool local = args.Contains("--local");
        int delay = int.TryParse(Option(args, "--delay"), out int seconds) && seconds is >= 0 and <= 240 ? seconds : 150;
        var folder = Path.GetFullPath(Option(args, "--exchange") ?? AppContext.BaseDirectory);
        if (OperatingSystem.IsWindows() && new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" }
            .Any(name => !File.Exists(Path.Combine(Environment.SystemDirectory, name))))
        {
            Console.Error.WriteLine("Le composant Microsoft Visual C++ x64 est manquant sur ce poste.");
            Console.Error.WriteLine("Lien officiel Microsoft : https://aka.ms/vc14/vc_redist.x64.exe");
            return 2;
        }
        Directory.CreateDirectory(folder);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InfiniteGPU", "PairTest", leader ? "First" : "Second");
        Directory.CreateDirectory(root);
        Console.WriteLine($"InfiniteGPU   |   Test a deux PC   |   PC {(leader ? "1" : "2")}");
        Console.WriteLine("Modele public SmolLM2 135M. Test CPU d'inference et d'entrainement LoRA.");
        Console.WriteLine("Cache local des poids publics. Aucun compte, credit, fichier personnel ou paiement.");
        if (!local)
            Console.WriteLine("Mode direct. Votre IP sera visible par le PC partenaire et le service STUN Cloudflare.");
        if (args.Length == 0)
        {
            Console.WriteLine("Lancez uniquement avec une invitation de votre autre PC.");
            Console.WriteLine("Appuyez sur Entree pour commencer ou fermez cette fenetre pour annuler.");
            if (Console.ReadLine() == null) return 130;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(settings.InviteMinutes + 12));
        var token = limit.Token;
        torch.set_num_threads(settings.CpuThreads);
        using var hub = new HubClient();
        using var cache = new TensorCache(root, settings.CacheMiB * 1048576L);
        Console.WriteLine("Verification de la revision publique et des poids de ce PC...");
        var model = await hub.ResolveAsync(Model, Pin, token);
        if (model.Config.NumHiddenLayers != 30 || model.Config.HiddenSize != 576 || !model.Config.TieWordEmbeddings)
            throw new InvalidDataException("Unexpected base model.");
        var work = TestWorkload();
        var first = new StageDefinition(model.Config, work, new LayerRange(0, 11));
        var second = new StageDefinition(model.Config, work, new LayerRange(11, 19));
        var stage = leader ? first : second;
        long capacity = settings.MemoryMiB * 1048576L;
        stage.Validate(capacity);
        var manifest = await cache.ManifestAsync(hub, model, stage, token);
        var stats = await cache.FetchAsync(hub, manifest, capacity, token);
        if (stats.AssignedBytes != (leader ? 134505216L : 134524800L)) throw new InvalidDataException("Incomplete assignment.");
        using var tokenizer = leader ? new DecoderTokenizer(await cache.FetchTokenizerAsync(hub, model, token)) : null;
        Console.WriteLine($"Couches {stage.Layers.Start + 1} a {stage.Layers.End} sur 30. Poids {stats.AssignedBytes:N0} octets. Telecharges {stats.DownloadedBytes:N0}.");
        if (args.Contains("--prepare")) return 0;
        await using var native = new DecoderStage(stage, cache, capacity, torch.CPU, token);
        if (!leader) Console.WriteLine($"En attente du fichier {Path.Combine(folder, FilePairing.Invitation)}");
        await using var link = await FilePairing.OpenAsync(folder, leader, local, settings.StunServers, FrameLimit,
            TimeSpan.FromMinutes(settings.InviteMinutes), TimeSpan.FromSeconds(settings.IdleSeconds), delay, token);
        var watch = Stopwatch.StartNew();
        var report = leader ? await LeadAsync(native, second, tokenizer!, link, token)
            : await ServeAsync(native, link, token);
        if (report.Version != Steps) throw new InvalidDataException("A peer did not complete all updates.");
        string path = Path.Combine(folder, $"Resultat-PC{(leader ? 1 : 2)}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.json");
        var json = JsonSerializer.Serialize(new
        {
            model = Model, revision = Pin, leader, local, stage.Layers, stats.AssignedBytes, stats.DownloadedBytes,
            settings.CpuThreads, elapsedSeconds = watch.Elapsed.TotalSeconds, link.SentBytes, link.ReceivedBytes,
            processId = Environment.ProcessId, peakMemory = Process.GetCurrentProcess().PeakWorkingSet64, report
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        await using (var result = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await result.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), token);
        Console.WriteLine($"Version {report.Version}, envoi {link.SentBytes:N0} octets, reception {link.ReceivedBytes:N0}.");
        Console.WriteLine($"Resultat sans identifiant de compte ni adresse reseau : {path}");
        return 0;
    }

    private static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i < args.Length - 1 ? args[i + 1] : null;
    }

    private static async Task<Metrics> LeadAsync(DecoderStage native, StageDefinition second,
        DecoderTokenizer tokenizer, IMessageChannel link, CancellationToken ct)
    {
        // The native stage is disposed by the outer scope. Only the remote transport is owned by this pipeline.
        await using var pipeline = new DecoderPipeline([new Local(native), new RemoteStage(second, link, FrameLimit)]);
        return await MeasureAsync(pipeline, tokenizer, ct);
    }

    private static async Task<Metrics> MeasureAsync(DecoderPipeline pipeline, DecoderTokenizer tokenizer, CancellationToken ct)
    {
        var ids = tokenizer.Encode(Prompt);
        var output = new List<int>();
        var timer = Stopwatch.StartNew();
        await foreach (var prediction in pipeline.GenerateAsync(ids, 5, ct)) output.Add(prediction.Id);
        double latency = timer.Elapsed.TotalMilliseconds / output.Count;
        var generated = tokenizer.Decode(output);
        Console.WriteLine($"Inference : {Prompt} =>{generated}");
        if (output[0] != 20590 || !generated.StartsWith(" Celsius", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected next token.");
        var sample = tokenizer.Encode(Prompt + " Celsius");
        double? start = null;
        double end = double.NaN;
        timer.Restart();
        for (int step = 1; step <= Steps; step++)
        {
            var report = await pipeline.TrainStepAsync(sample, 0.1, 1, ct);
            start ??= report.Loss;
            end = report.Loss;
            Console.WriteLine($"Entrainement LoRA {report.Version}/{Steps}   perte {report.Loss:F6}");
        }
        timer.Stop();
        if (start == null || !double.IsFinite(end) || end >= start)
            throw new InvalidDataException("The joint training check did not converge.");
        var adapted = new List<int>();
        await foreach (var prediction in pipeline.GenerateAsync(ids, 1, ct)) adapted.Add(prediction.Id);
        if (adapted.Single() != 20590) throw new InvalidDataException("Incorrect adapted prediction.");
        Console.WriteLine($"Inference adaptee : {Prompt} =>{tokenizer.Decode(adapted)}");
        return new(pipeline.Version, (ids.Length * 2 + output.Count - 1) + Steps * (sample.Length - 1),
            output.Count + 1 + Steps, start, end, generated, latency, timer.Elapsed.TotalSeconds);
    }

    private sealed class Local(DecoderStage stage) : IDecoderStage
    {
        public StageDefinition Definition => stage.Definition;
        public DecoderTrainingProfile TrainingProfile => stage.TrainingProfile;
        public ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct) => stage.RunAsync(request, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<Metrics> ServeAsync(DecoderStage stage, IMessageChannel channel, CancellationToken ct)
    {
        int version = 0, calls = 0, positions = 0;
        bool inferenceAfterTraining = false;
        int width = stage.Definition.Config.HiddenSize;
        while (true)
        {
            var frame = await channel.ReceiveAsync(FrameLimit, ct);
            if (frame.Kind == MessageKind.Finish) break;
            frame.Ensure(MessageKind.Execute);
            var request = DecoderCodec.ReadRequest(frame.Body, FrameLimit);
            if (++calls > 96 || request.Session == Guid.Empty || request.Tokens != null || request.Checkpoint != null ||
                request.SequenceLengths != null || request.Op is not (DecoderOp.Decode or DecoderOp.Release or DecoderOp.Forward
                   or DecoderOp.Backward or DecoderOp.Prepare or DecoderOp.Commit or DecoderOp.Abort) ||
                request.Position is < 0 or > 128 || request.Version > Steps || request.Version < 0 ||
                request.Op == DecoderOp.Commit && (version >= Steps || !double.IsFinite(request.StepSize) ||
                    request.StepSize is <= 0 or > 0.1) ||
                request.Activations is { } data && (data.Length > 48 * width || data.Length % width != 0))
                throw new InvalidDataException("Operation outside the fixed test.");
            if (request.Op is DecoderOp.Forward or DecoderOp.Decode)
            {
                if (request.Activations == null || (positions += request.Activations.Length / width) > 256)
                    throw new InvalidDataException("Token budget exceeded.");
                if (request.Op == DecoderOp.Decode && version == Steps) inferenceAfterTraining = true;
            }
            var reply = await stage.RunAsync(request, ct);
            if (request.Op == DecoderOp.Commit)
            {
                version = reply.Version;
                Console.WriteLine($"Entrainement synchronise {version}/{Steps}.");
            }
            await DecoderCodec.SendReplyAsync(channel, reply, 0, false, ct);
        }
        if (!inferenceAfterTraining || version != Steps) throw new InvalidDataException("Incomplete test.");
        return new(version, positions, calls);
    }
}
