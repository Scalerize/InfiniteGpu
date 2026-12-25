using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class PatchVideoChecks
{
    // Use real weights from one layer and a deterministic input instead of downloading
    // the whole checkpoint. Export both files needed by SandboxTests --pipeline-stage.
    private static void ProbeLayer(string[] args, CancellationToken ct)
    {
        if (args is not [var snapshot, var header, var length, var subset, var tileText, var device, var destination, .. var compare]
            || compare.Length > 1 || Directory.Exists(destination))
            throw new ArgumentException("Expected layer snapshot header bytes layer_directory tile worker_MiB new_directory [reference_directory].");

        const long mib = 1 << 20;
        int tile = int.Parse(tileText), capacity = int.Parse(device);
        long bytes = long.Parse(length);
        var index = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ParseHeader(index, "model.safetensors", File.ReadAllBytes(header), bytes);
        using var description = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(snapshot, "config.json")));
        var source = index.Values.ToArray();
        var binding = TensorSchema.Bind(description.RootElement, source);
        var network = binding.Network;
        var clip = network.PatchVideo ?? throw new InvalidDataException("A video model is required.");
        if (clip.Independent || clip.Attention == PatchVideoAttention.Divided)
            throw new NotSupportedException("A joint attention sequence is required.");
        var metadata = binding.ResolvedConfig ?? throw new InvalidDataException("A bound configuration is required.");
        var layout = network.Measure(source, metadata.Length);
        var workspace = clip.Workspace(tile, 128 * 1024, 640 * 480, true);
        PipelineDevice worker = new(Guid.NewGuid(), checked(capacity * mib), bytes, 10, 100, 1, false);
        var planner = new DevicePlanner(layout, 256 * mib, workspace, [worker], 0, 0);
        var stages = planner.PlanWithStreaming(0, network.Blocks, network.Blocks, 1)
            .Select(s => new PipelineStage(s.Stage.Range.Start, s.Stage.Range.Count, s.Stage.MemoryBytes,
                s.Stage.DownloadBytes) { StreamFromBytes = s.StreamFromBytes }).ToArray();
        Require(stages.Length == network.Blocks && stages[1] is { First: 1, Count: 1 }, "Layer was not isolated.");

        var root = Directory.CreateDirectory(destination);
        string model = root.CreateSubdirectory("model").FullName;
        File.Copy(Path.Combine(subset, "model.safetensors"), Path.Combine(model, "model.safetensors"));
        File.WriteAllBytes(Path.Combine(model, "config.json"), metadata);
        var archive = new SafeTensorArchive(model);
        var names = network.StageIndex(source).Where(t => network.BlockFor(t.Name) == 1)
            .ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var t in archive.Tensors)
            Require(names.Remove(t.Name, out var item) && t.Length == item.Length && t.DType == item.DType &&
                t.Dimensions.SequenceEqual(item.Dimensions), "Unassigned or inconsistent layer tensor.");
        Require(names.Count == 0, "Incomplete layer.");
        long assigned = archive.Tensors.Sum(t => t.Length);

        set_num_threads(1);
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = tile };
        var job = new PipelineJob("test/layer", "", "video-feature-extraction", bytes, [], [], 1, PipelineBundle.Runtime, limits);
        PipelineParameters Parameters(int stage) => new(job, [], new(stages, stage));
        using var weights = new ModelWeights(archive, ct);
        var prior = new StageContext(root.FullName, model, weights, Parameters(0), limits, ct);
        using (var scope = NewDisposeScope())
        using (var generator = new Generator(3921, CPU))
        using (var stream = new ActivationStream(prior, true))
            stream.Write(randn([1, clip.Tokens, clip.Width], generator: generator), tensor(0));
        File.Move(prior.OutputPath, prior.InputPath);
        var request = new PipelineRequest(1, Parameters(1));
        var reply = PipelineRunner.Run(root.FullName, request, ct);
        Require(reply is { Ok: true, Format: "igpa" } && new FileInfo(prior.OutputPath).Length == clip.TransferBytes(1),
            "Invalid layer result.");
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"Layer 0, random input {clip.Tokens}×{clip.Width}, {assigned} B weights, tile {tile}, " +
            $"stream from {stages[1].StreamFromBytes} B, elapsed {reply.Seconds:F3}s, workspace {workspace[1] / (double)mib:F2} MiB, " +
            $"peak commit {process.PeakPagedMemorySize64 / (double)mib:F2}/{stages[1].MemoryBytes / (double)mib:F2} MiB.");
        OfflineStageReference.Save(root.FullName, request, reply);
        File.Move(prior.OutputPath, Path.Combine(root.CreateSubdirectory("next").FullName, "input.activation"));
        if (compare.Length == 0) return;
        using var check = NewDisposeScope();
        var error = new ActivationError();
        error.Add(Read(compare[0]), Read(root.FullName));
        error.Verify(1e-4f);

        Tensor Read(string path)
        {
            var next = prior with { Directory = Path.Combine(path, "next"), Parameters = Parameters(2) };
            using var input = new ActivationStream(next, false);
            var pair = input.ReadBounded(ActivationLimit.Floats(3, clip.Tokens, clip.Width), ActivationLimit.Integers());
            input.ExpectEnd();
            Require(pair[0].shape.AsSpan().SequenceEqual([1L, clip.Tokens, clip.Width]) && pair[1].item<int>() == 0,
                "Invalid comparison activation.");
            return pair[0];
        }
    }
}
