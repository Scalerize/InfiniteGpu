using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;

internal static partial class TriplaneChecks
{
    private const long MiB = 1L << 20;

    internal static async Task ExportAsync(string[] args, CancellationToken ct)
    {
        string? resume = null;
        if (args is [.., "--resume", var previous])
        {
            resume = previous;
            args = args[..^2];
        }
        if (args is not [var settings, var cache, var repository, var revision, var image, var resolution, var directory])
            throw new ArgumentException("Expected settings, Hub cache, model, revision, input image, mesh side and new export directory.");
        if (Directory.Exists(directory)) throw new IOException("An unused export directory is required.");
        var fixture = SpatialRepositoryFixture.Read(settings, cache, repository, revision);
        using var hub = new HubClient(new RepositoryFixture(fixture.Main, fixture.Components));
        var bundle = await hub.InspectAsync(repository, revision, ct, fixture.Policy);
        var layout = bundle.Layout!.WithAllocationMargin(15);
        var model = layout.Network.Triplane ?? throw new InvalidDataException("A triplane checkpoint is required.");
        var size = SKBitmap.DecodeBounds(image);
        long pixels = Math.Max((long)size.Width * size.Height, (long)model.ImageSize * model.ImageSize);
        if (size.Width <= 0 || size.Height <= 0 || pixels > fixture.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid fixture image.");
        int requested = int.Parse(resolution, CultureInfo.InvariantCulture);
        var limits = fixture.Limits with { MeshResolution = requested, MaxImagePixels = checked((int)pixels) };
        long input = new FileInfo(image).Length;
        var devices = new[] { 512, 504 }.Select(m => new PipelineDevice(Guid.NewGuid(), m * MiB,
            64L << 30, 20, 200, 1, false)).ToArray();
        long[] Workspace(int tile) => model.Workspace(tile, pixels, input, layout.Blocks[0].Resident, requested);
        var planner = new DevicePlanner(layout, 256 * MiB, Workspace(limits.PrefillChunkTokens), devices, 0, input);
        var plan = planner.PlanWithTiles(0, 0, model.Blocks, 1,
            new GenerationBudget(layout.Network.Positions, 1, limits.PrefillChunkTokens), Workspace);
        limits.PrefillChunkTokens = plan.PrefillChunkTokens;
        var stages = plan.Stages.Select(p =>
        {
            long room = Math.Min(p.MemoryLimit - p.Stage.MemoryBytes, (long)limits.MatrixWorkspaceMiB << 20);
            long extra = p.StreamFromBytes == 0 && limits.MatrixRelativeTolerance > 0
                ? layout.MatrixWorkspace(p.Stage.Range, layout.Network.Positions, room) : 0;
            return new PipelineStage(p.Stage.Range.Start, p.Stage.Range.Count, checked(p.Stage.MemoryBytes + extra),
                p.Stage.DownloadBytes, extra) { StreamFromBytes = p.StreamFromBytes };
        }).ToArray();
        Console.WriteLine($"{model.Image.Tokens} image tokens, {model.Planes.Tokens} queries, {model.Blocks} blocks, " +
            $"mesh {model.MeshSide(requested)}, tile {limits.PrefillChunkTokens}, {stages.Length} placements.");
        if (resume == null) await RunStagesAsync(bundle, fixture.Policy, hub, limits, stages, image, directory, true, ct);
        else await ResumeAsync(bundle, fixture.Policy, hub, limits, stages, image, directory, resume, ct);
    }

    // The requested grid only affects the final stage. Reuse an existing prefix only if its
    // image, model revision, layer cuts, tile geometry and received frame match exactly.
    private static async Task ResumeAsync(PipelineBundle bundle, HubReadPolicy policy, HubClient hub,
        PipelineRuntimeLimits limits, PipelineStage[] stages, string image, string root, string previous, CancellationToken ct)
    {
        int i = stages.Length - 1;
        if (i <= 0) throw new InvalidDataException("A previous stage is required.");
        string source = Path.Combine(previous, $"stage-{i}-0");
        var old = JsonSerializer.Deserialize<PipelineRequest>(File.ReadAllBytes(Path.Combine(source, "request.json")),
            JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing reference request.");
        var prior = old.Parameters.Pipeline;
        if (prior.Model != bundle.Repository || prior.Revision != bundle.Revision ||
            prior.Limits?.PrefillChunkTokens != limits.PrefillChunkTokens ||
            old.Parameters.Partition is not { } partition || partition.Index != i ||
            !partition.Stages[..i].SequenceEqual(stages[..i]) || partition.Stages[i].First != stages[i].First ||
            !Same(image, Path.Combine(previous, "stage-0-0", "input.image")) ||
            !Same(Path.Combine(source, "input.activation"), Path.Combine(previous, $"stage-{i - 1}-0", "expected.activation")))
            throw new InvalidDataException("Incompatible prefix for mesh replay.");
        var stage = stages[i];
        var work = Directory.CreateDirectory(Path.Combine(root, $"stage-{i}-0")).FullName;
        var weights = Directory.CreateDirectory(Path.Combine(root, $"weights-stage-{i}")).FullName;
        File.Copy(Path.Combine(source, "input.activation"), Path.Combine(work, "input.activation"));
        await hub.MaterializeAsync(bundle, new(stage.First, stage.Count), policy, weights, ct);
        var job = prior with { Limits = limits };
        var parameters = new PipelineParameters(job, [], new PipelinePartition(stages, i));
        var reply = PipelineRunner.RunModel(work, weights, parameters, limits, 1, ct);
        if (!reply.Ok || reply.Format != "ply") throw new InvalidDataException("No surface result.");
        OfflineStageReference.Save(work, new(1, parameters), reply);
        CheckPly(Path.Combine(work, "result.bin"), bundle.Network!.Triplane!.Field.Radius);
        Console.WriteLine($"PASS final stage {i} from verified prefix, {reply.Seconds:F3}s, {stage.MemoryBytes / (double)MiB:F2} MiB budget.");

        static bool Same(string a, string b)
        {
            using var left = File.OpenRead(a);
            using var right = File.OpenRead(b);
            return SHA256.HashData(left).AsSpan().SequenceEqual(SHA256.HashData(right));
        }
    }

    private static async Task<string> RunStagesAsync(PipelineBundle bundle, HubReadPolicy policy, HubClient hub,
        PipelineRuntimeLimits limits, PipelineStage[] stages, string image, string root, bool export, CancellationToken ct)
    {
        var network = bundle.Network!;
        var model = network.Triplane!;
        var job = new PipelineJob(bundle.Repository, bundle.Revision, "image-to-3d", bundle.Bytes, [], [], 1, PipelineBundle.Runtime, limits);
        string DirectoryFor(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var chain = new OfflineStageChain(job, [], stages, 1, export ? 2 : 1, export, DirectoryFor,
            work => File.Copy(image, Path.Combine(work, "input.image")));
        var seen = new HashSet<string>();
        long transferred = 0, predicted = 0;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < stages.Length; i++)
        {
            var assignment = stages[i];
            var range = new LayerRange(assignment.First, assignment.Count);
            string local = DirectoryFor($"weights-stage-{i}");
            await hub.MaterializeAsync(bundle, range, policy, local, ct);
            var part = new SafeTensorArchive(local);
            if (part.Tensors.Any(t => !network.Includes(t.Name, range) || !seen.Add(t.Name)))
                throw new InvalidDataException("Duplicate or foreign tensor.");
            long bytes = part.Tensors.Sum(t => t.Length);
            transferred += bytes;
            if (export) Console.WriteLine($"[{range.Start},{range.End}) estimated {assignment.MemoryBytes / (double)MiB:F2} MiB, " +
                $"stream from {assignment.StreamFromBytes}B, {bytes}B weights.");
            var reply = chain.Run(i, local, export, ct);
            predicted += model.TransferBytes(range.End - 1);
            if (chain.ActivationBytes != predicted || reply.Format != (i == stages.Length - 1 ? "ply" : "igpa"))
                throw new InvalidDataException("Incorrect activation estimate or worker output.");
        }
        if (bundle.Index!.Count(t => network.Includes(t.Name, new(0, model.Blocks))) != seen.Count ||
            bundle.Layout!.Blocks.Sum(b => b.Transfer) != transferred) throw new InvalidDataException("Unassigned plane weights.");
        string file = Path.Combine(root, $"stage-{stages.Length - 1}-0", "result.bin");
        CheckPly(file, model.Field.Radius);
        Console.WriteLine($"PASS {seen.Count} tensors, {stages.Length} stages {transferred}B weights, " +
            $"{chain.ActivationBytes}B activations, {chain.Seconds:F3}s compute, {watch.Elapsed.TotalSeconds:F3}s with transfers.");
        return file;
    }

    private static (int Vertices, int Faces) CheckPly(string path, float radius)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        var header = new StringBuilder();
        while (true)
        {
            char c = (char)reader.ReadByte();
            header.Append(c);
            if (c == '\n' && header.ToString().EndsWith("end_header\n", StringComparison.Ordinal)) break;
        }
        var lines = header.ToString().Split('\n');
        int Count(string role) => int.Parse(lines.Single(s => s.StartsWith("element " + role + " ", StringComparison.Ordinal))
            .Split(' ')[^1], CultureInfo.InvariantCulture);
        int vertices = Count("vertex"), faces = Count("face");
        if (vertices < 3 || faces < 1 || stream.Length != stream.Position + 15L * vertices + 13L * faces)
            throw new InvalidDataException("Malformed mesh header.");
        for (int i = 0; i < vertices; ++i)
        {
            for (int axis = 0; axis < 3; ++axis)
            {
                float value = reader.ReadSingle();
                if (!float.IsFinite(value) || Math.Abs(value) > radius + 1e-5f) throw new InvalidDataException("Vertex outside the field.");
            }
            reader.ReadByte();
            reader.ReadByte();
            reader.ReadByte();
        }
        for (int i = 0; i < faces; ++i)
        {
            if (reader.ReadByte() != 3) throw new InvalidDataException("Expected triangle mesh.");
            int a = reader.ReadInt32(), b = reader.ReadInt32(), c = reader.ReadInt32();
            if ((uint)a >= vertices || (uint)b >= vertices || (uint)c >= vertices || a == b || a == c || b == c)
                throw new InvalidDataException("Invalid mesh indices.");
        }
        Console.WriteLine($"PASS binary PLY {vertices} vertices, {faces} faces, {stream.Length} bytes.");
        return (vertices, faces);
    }
}
