using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal sealed partial class LiToWindowAudit(LiToConfiguration config, SafeTensorArchive archive, DirectoryInfo work)
{
    internal static void Run(string[] args)
    {
        long initial = Tensor.TotalCount;
        set_num_threads(1);
        using var guard = inference_mode();
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-PointWindows-");
        try
        {
            using var scope = NewDisposeScope();
            string folder;
            LiToConfiguration model;
            if (args is [var path])
            {
                folder = path;
                model = JsonSerializer.Deserialize<LiToConfiguration>(File.ReadAllBytes(Path.Combine(folder, "geometry.json"))) ??
                    throw new InvalidDataException("A bound decoder description is required.");
            }
            else if (args is [var checkpoint, var volume])
            {
                var entries = TorchCheckpoint.Read(checkpoint, SafeTensorArchive.MaxHeaderBytes);
                var external = new Dictionary<string, WeightSlice>();
                SafeTensorArchive.ReadShard(external, volume, SafeTensorArchive.MaxHeaderBytes);
                model = LiToConfiguration.FromWeights(entries.Concat(external.Values.Select(t =>
                    t with { Name = LiToConfiguration.Volume + t.Name })), 8192);
                folder = root.CreateSubdirectory("points").FullName;
                LocalCheckpoint.Write(folder, entries.Where(t => model.BlockOf(t.Name) >= model.PointStart).ToArray());
            }
            else if (args.Length == 0)
            {
                var fixture = new LiToFixture();
                model = LiToConfiguration.FromWeights(fixture.Weights, LiToFixture.Tokens) with { WindowSize = .5f };
                folder = root.CreateSubdirectory("points").FullName;
                fixture.Write(folder, model, model.PointStart);
            }
            else throw new ArgumentException("Expected a compact point decoder directory or generation and volume checkpoints.");
            model.Validate();
            new LiToWindowAudit(model, new SafeTensorArchive(folder), root).Compare();
        }
        finally { root.Delete(true); }
        if (Tensor.TotalCount != initial) throw new InvalidDataException("A window test retained tensors.");
    }

    private readonly PipelineRuntimeLimits _limits = new() { MaxOutputMiB = 1024, PrefillChunkTokens = 128 };

    private Tensor Occupied()
    {
        int side = config.GridSize;
        int spacing = Math.Max(1, side / 16);
        var cells = new List<int>();
        for (int x = spacing / 2; x < side; x += spacing)
        for (int y = spacing / 2; y < side; y += spacing)
        for (int z = spacing / 2; z < side; z += spacing)
        {
            float radius = Distance(x) + Distance(y) + Distance(z);
            if (radius is > .2f and < .72f) cells.Add((x * side + y) * side + z);
        }
        return tensor(cells.ToArray());

        float Distance(int value)
        {
            float p = (value + .5f) * 2f / side - 1;
            return p * p;
        }
    }

    private ModelWeights Open(int layer)
    {
        var tensors = archive.Tensors.Where(w => config.BlockOf(w.Name) == config.PointStart + layer).ToArray();
        if (tensors.Length == 0) throw new InvalidDataException("Missing point-layer weights.");
        string directory = work.CreateSubdirectory("layer").FullName;
        LocalCheckpoint.Write(directory, tensors);
        return new ModelWeights(new SafeTensorArchive(directory), default);
    }

    private byte[] Body(ModelWeights weights, Tensor positions, Tensor state)
    {
        string path = work.CreateSubdirectory("output").FullName;
        var stage = LiToChecks.Context(path, weights, _limits);
        var network = new LiToPerceiver(weights, config, _limits.PrefillChunkTokens, default);
        new LiToPly(stage, config, network).Write(positions, state);
        string file = Path.Combine(path, "result.bin");
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None, 4096, FileOptions.DeleteOnClose);
        int count = checked((int)positions.size(0) * config.Expansion);
        stream.Position = config.VertexHeader(count).Length;
        var data = new byte[checked(config.VertexBytes * count)];
        stream.ReadExactly(data);
        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected vertex payload.");
        return data;
    }

    private static double Error(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> output)
    {
        if (expected.Length != output.Length) throw new InvalidDataException("Missing vertices.");
        var a = MemoryMarshal.Cast<byte, float>(expected);
        var b = MemoryMarshal.Cast<byte, float>(output);
        float error = 0;
        for (int i = 0; i < a.Length; ++i) error = Math.Max(error, Math.Abs(a[i] - b[i]));
        return error;
    }
}
