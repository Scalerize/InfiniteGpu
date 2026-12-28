using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Peer;
using TorchSharp;

namespace InfiniteGPU.Pair;

/// <summary>A pinned, finite calculation. No executable content or model identifier comes from the other PC.</summary>
internal static partial class QwenExperiment
{
    private const string Model = "Qwen/Qwen2.5-14B";
    private const string Commit = "97e1e76335b7017d8f67c08a19d103c0504298c9";
    private const int FrameLimit = 512 * 1024;
    private const long MiB = 1048576;
    private const int Boundary = 2;
    private const long FirstBytes = 2658209792;
    private const long SecondBytes = 26881857536;
    private const int Steps = 3;
    private const string Prompt = "The capital of France is";
    private static readonly int[] Prefix = [785, 6722, 315, 9625, 374];
    private static readonly int[] Targets = [6722, 315, 9625, 374, 12095];

    private static string? Value(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i < args.Length - 1 ? args[i + 1] : null;
    }

    private static void Requirements()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" }.Any(name =>
                !File.Exists(Path.Combine(Environment.SystemDirectory, name))))
        {
            Console.Error.WriteLine("Microsoft Visual C++ x64 requis. https://aka.ms/vc14/vc_redist.x64.exe");
            throw new PlatformNotSupportedException();
        }
    }

    internal static async Task<int> RunAsync(string[] args, PairSettings settings, CancellationToken ct)
    {
        Requirements();
        bool leader = args.Contains("--lead");
        bool local = args.Contains("--local");
        bool pilot = args.Contains("--pilot");
        bool prepareOnly = args.Contains("--prepare");
        bool gpuTest = settings.Scenario == "Qwen14BCachedAmd" || local && args.Contains("--gpu");
        bool gpu = gpuTest && !leader;
        bool cached = !pilot && (gpuTest || settings.Scenario == "Qwen14BCached" || args.Contains("--cached"));
        var folder = Path.GetFullPath(Value(args, "--exchange") ??
            (cached && !leader ? Path.Combine(AppContext.BaseDirectory, gpu ? "Connexion-AMD" : "Connexion-02") : AppContext.BaseDirectory));
        Directory.CreateDirectory(folder);
        if (pilot && !local) throw new ArgumentException("Local pilot only.");
        int delay = local && int.TryParse(Value(args, "--delay"), out var number) ? Math.Clamp(number, 0, 180) : 150;
        int workers = pilot || leader ? 2 : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        long capacity = pilot ? 1792 * MiB : (leader ? 2048 : 30000) * MiB;
        long hardLimit = pilot ? 2304 * MiB : (leader ? 2304 : 30720) * MiB;
        var expected = leader ? FirstBytes : SecondBytes;
        var name = pilot ? "Qwen/Qwen2.5-0.5B" : Model;
        Console.WriteLine($"InfiniteGPU   |   {name}   |   PC {(leader ? "1" : "2")}");
        Console.WriteLine($"CPU BF16, {workers} threads. Plafond du processus : {hardLimit / MiB} Mio.");
        if (gpu) Console.WriteLine("Calcul hybride CPU + GPU DirectX 12. Matrices GPU et buffers limites a 1 536 Mio.");
        if (cached) Console.WriteLine("Nouvel essai. Cache de poids existant uniquement. Aucun poids ne sera telecharge.");
        else if (!pilot) Console.WriteLine($"Poids publics de cette partie : {expected / 1e9:F2} Go au premier lancement.");
        Console.WriteLine("Inference, 3 mises a jour LoRA et controle final. Aucun compte, paiement ou fichier utilisateur.");
        if (!local) Console.WriteLine("L'adresse IP sera visible par le pair et le STUN Cloudflare.");
        if (args.Length == 0)
        {
            Console.WriteLine("Utilisez exclusivement une invitation recue de votre autre PC.");
            Console.WriteLine("Appuyez sur Entree pour preparer les poids, ou fermez cette fenetre pour annuler.");
            if (Console.ReadLine() == null) return 130;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromHours(6));
        var token = limit.Token;
        bool inspect = local && args.Contains("--layout-only");
        using var cap = Desktop.Services.WindowsWorkerJob.LimitCurrentProcess(inspect ? 1536 * MiB : hardLimit);
        Environment.SetEnvironmentVariable("OMP_NUM_THREADS", workers.ToString());
        Environment.SetEnvironmentVariable("MKL_NUM_THREADS", workers.ToString());
        Environment.SetEnvironmentVariable("ONEDNN_PRIMITIVE_CACHE_CAPACITY", "8");
        if (cached && !leader && System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            Environment.SetEnvironmentVariable("ONEDNN_MAX_CPU_ISA", "AVX2");
        torch.set_num_threads(workers);
        using var graphics = gpu ? PairGraphics.Open(local && args.Contains("--any-gpu"), pilot) : null;
        using var hub = new HubClient();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InfiniteGPU", "PairTest", leader ? "Qwen14B-First" : "Qwen14B-Second");
        using var cache = pilot ? null : new TensorCache(root, (leader ? 3072 : 26624) * MiB);
        var source = pilot ? Value(args, "--source") ?? throw new ArgumentException("Pilot folder required.") : null;
        Console.WriteLine("Verification de la configuration et de la revision...");
        var remote = pilot ? null : await hub.ResolveAsync(Model, Commit, token);
        var config = remote?.Config ?? DecoderConfig.Read(source!);
        if (config.ModelType != "qwen2" || config.SourceWeightBytes != 2 || config.NumHiddenLayers != (pilot ? 24 : 48) ||
            config.HiddenSize != (pilot ? 896 : 5120) || config.TieWordEmbeddings != pilot)
            throw new InvalidDataException("Unexpected Qwen model.");
        var work = new Workload(32, 8, 1, AdapterRank: 4, WeightBytes: 2, SourceWeightBytes: 2);
        var first = new StageDefinition(config, work, new LayerRange(0, Boundary));
        var second = new StageDefinition(config, work, new LayerRange(Boundary, config.NumHiddenLayers - Boundary));
        var stage = leader ? first : second;
        stage.Validate(capacity);
        var assigned = PipelinePlanner.StoredBytes(config.Shape, work, stage.Layers);
        if (!pilot && assigned != expected) throw new InvalidDataException("Unexpected weight budget.");
        Console.WriteLine($"Couches {stage.Layers.Start+1} a {stage.Layers.End} sur {config.NumHiddenLayers}.");
        long downloaded = 0;
        IWeights weights;
        string? tokenizerDirectory = null;
        if (pilot)
        {
            weights = new SafeTensorArchive(source!);
            tokenizerDirectory = source;
        }
        else
        {
            var manifest = await cache!.ManifestAsync(hub, remote!, stage, token);
            if (manifest.Weights.Sum(t => t.Slice.Length) != expected || manifest.Weights.Any(t => t.Slice.DType != "BF16"))
                throw new InvalidDataException("The selected revision differs from the expected layout.");
            if (inspect)
            {
                Console.WriteLine($"Manifeste valide. {manifest.Weights.Length} tenseurs pour {expected} octets.");
                return 0;
            }
            Console.WriteLine(cached ? "Verification du cache local..." : "Lecture du cache et chargement des tenseurs manquants...");
            int previous = -1;
            var sync = new object();
            void Progress(long bytes)
            {
                lock (sync)
                {
                    int percent = (int)(bytes * 100 / expected);
                    if (percent <= previous) return;
                    previous = percent;
                    Console.WriteLine($"{percent,3}%   {bytes / 1e9:F2} Go acquis");
                }
            }
            var stats = await cache.FetchAsync(hub, manifest, capacity, token, progress: Progress, cachedOnly: cached);
            downloaded = stats.DownloadedBytes;
            if (leader) tokenizerDirectory = await cache.FetchTokenizerAsync(hub, remote!, token);
            weights = cache;
        }
        using var tokenizer = leader ? new DecoderTokenizer(tokenizerDirectory!) : null;
        if (tokenizer != null && (!tokenizer.Encode(Prompt).SequenceEqual(Prefix) ||
            !tokenizer.Encode(Prompt + " Paris").Skip(1).SequenceEqual(Targets)))
            throw new InvalidDataException("Unexpected prompt tokenization.");
        Console.WriteLine($"Poids prets. {assigned:N0} octets, dont {downloaded:N0} telecharges.");
        if (prepareOnly) return 0;
        if (!leader && !local)
        {
            Console.WriteLine("PRET. Dites au PC 1 de generer l'invitation. Deposez ensuite Invitation.igpu ici.");
            Console.WriteLine(folder);
            while (!File.Exists(Path.Combine(folder, FilePairing.Invitation))) await Task.Delay(500, token);
        }

        await using var native = new DecoderStage(stage, weights, capacity, torch.CPU, token, graphics?.Device);
        Console.WriteLine($"Etape chargee. {native.MappedFiles} fichiers de poids mappes.");
        if (args.Contains("--load-only"))
        {
            if (leader && local)
            {
                var session = Guid.NewGuid();
                var initial = await native.RunAsync(new DecoderRequest(DecoderOp.Decode, session, Tokens: Prefix), token);
                if (initial.Activations?.Length != Prefix.Length * config.HiddenSize ||
                    !initial.Activations.All(float.IsFinite)) throw new InvalidDataException("Invalid first stage.");
                await native.RunAsync(new DecoderRequest(DecoderOp.Release, session), token);
                Console.WriteLine($"Prefill local valide. {initial.Activations.Length} activations, pic {Process.GetCurrentProcess().PeakWorkingSet64 / MiB} Mio.");
            }
            return 0;
        }
        await using var link = await FilePairing.OpenAsync(folder, leader, local, settings.StunServers,
            FrameLimit, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(22), delay, token);
        var timer = Stopwatch.StartNew();
        var run = leader ? await LeadAsync(native, second, tokenizer!, link, token)
            : await ServeAsync(native, link, token);
        if (run.Version != Steps) throw new InvalidDataException("Incomplete training.");
        var acceleration = graphics?.Report();
        var json = JsonSerializer.Serialize(new
        {
            model = name, revision = remote?.Commit, leader, local, stage.Layers, assigned, downloaded, workers,
            precision = "bfloat16", memoryLimitBytes = hardLimit, native.MappedFiles,
            elapsedSeconds = timer.Elapsed.TotalSeconds, link.SentBytes, link.ReceivedBytes,
            processId = Environment.ProcessId, peakMemory = Process.GetCurrentProcess().PeakWorkingSet64, run, acceleration
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        var path = Path.Combine(folder, $"Resultat-PC{(leader ? 1 : 2)}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.json");
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), token);
        Console.WriteLine($"Resultat sans identifiant ni adresse IP : {path}");
        if (acceleration is { Verified: false })
            throw new InvalidOperationException("Hardware execution could not be verified.");
        return 0;
    }
}
