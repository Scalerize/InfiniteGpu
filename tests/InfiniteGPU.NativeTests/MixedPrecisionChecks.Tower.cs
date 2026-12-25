using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class MixedPrecisionChecks
{
    // A real, complete prefix is enough to verify patch extraction, quantized
    // attention and the same IGPA boundary used by remote vision workers.
    private static void CheckTower(string source, string headers, string checkpoint,
        string image, string output, int threads, int? tile)
    {
        var slices = Headers(source, headers);
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "config.json")));
        var spec = TensorSchema.Bind(config.RootElement, slices);
        var network = spec.Network;
        var geometry = network.Gated ?? throw new InvalidDataException("Expected an axial vision tower.");
        var tower = geometry.VisionConfig!;
        var archive = new SafeTensorArchive(checkpoint);
        int blocks = archive.Tensors.Max(t => network.BlockFor(t.Name)) + 1;
        if (blocks < 2 || blocks >= geometry.Embedding) throw new InvalidDataException("Expected visual encoder blocks.");
        var selected = slices.Where(t => network.Includes(t.Name, new(0, blocks))).ToArray();
        if (selected.Length != archive.Tensors.Count) throw new InvalidDataException("Unexpected tensor count.");
        var index = new BlockMatrixIndex(archive.Tensors);
        foreach (var slice in selected)
        {
            var local = archive.Resolve(slice.Name);
            if (local.DType != slice.DType || local.Length != slice.Length || !local.Dimensions.SequenceEqual(slice.Dimensions))
                throw new InvalidDataException($"Invalid slice {slice.Name}.");
            if (index.For(slice.Name) is { } matrix && matrix.Values.Name == slice.Name) CheckRows(matrix);
        }

        var root = Directory.CreateDirectory(output);
        var layout = network.Measure(slices, 0);
        bool video = Path.GetExtension(image).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        var limits = new PipelineRuntimeLimits();
        if (tile.HasValue) limits.PrefillChunkTokens = tile.Value;
        tower = AxialProcessor.Load(source).Apply(tower);
        geometry = geometry with { VisionConfig = tower };
        limits = MediaPromptChecks.MeasureSource(tower, limits, image, video);
        bool grid = video || limits.InputGridRows > 0;
        int maxPatches = limits.InputGridRows > 0 ? limits.InputGridRows : tower.Patches;
        long bytes = new FileInfo(image).Length;
        var budget = MediaPromptChecks.VisualBudget(layout, geometry, limits, bytes, video);
        var job = new PipelineJob("local/fixture", RepositoryFixture.Revision, video ? "video-text-to-text" : "image-text-to-text",
            selected.Sum(t => t.Length), [], [], 1, PipelineBundle.Runtime, limits);
        byte[] reference = Run(1);
        byte[] split = Run(blocks);
        if (!reference.AsSpan().SequenceEqual(split)) throw new InvalidDataException("The image activation changed.");
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"PASS {blocks} visual blocks, {tower.HiddenSize} channels, " +
            $"SHA256 {Convert.ToHexString(split)}, peak commit {process.PeakPagedMemorySize64 / (double)MiB:F1} MiB.");

        byte[] Run(int stages)
        {
            var directory = root.CreateSubdirectory($"parts-{stages}");
            string Local(string name) => directory.CreateSubdirectory(name).FullName;
            var plan = new PipelineStage[stages + 1];
            for (int i = 0; i < stages; i++)
            {
                int count = stages == 1 ? blocks : 1;
                plan[i] = budget(i, count);
            }
            plan[^1] = new(blocks, network.Blocks - blocks, 0, 0);
            var chain = new OfflineStageChain(job, [], plan, 1, threads, true, Local,
                path => File.Copy(image, Path.Combine(path, video ? "input.video" : "input.image")));
            for (int i = 0; i < stages; i++)
            {
                var stage = plan[i];
                var range = new LayerRange(stage.First, stage.Count);
                string folder = Local($"weights-stage-{i}");
                var tensors = archive.Tensors.Where(t => network.Includes(t.Name, range)).ToArray();
                LocalCheckpoint.Write(folder, tensors);
                File.WriteAllBytes(Path.Combine(folder, "config.json"), spec.ResolvedConfig ??
                    JsonSerializer.SerializeToUtf8Bytes(config.RootElement));
                if (i == 0)
                    foreach (string file in AxialProcessor.Files)
                        if (File.Exists(Path.Combine(source, file))) File.Copy(Path.Combine(source, file), Path.Combine(folder, file));
                var reply = chain.Run(i, folder, true, default);
                if (reply.Format != "igpa") throw new InvalidDataException("Missing patch activation.");
                Console.WriteLine($"[{range.Start},{range.End}) {tensors.Length} tensors {tensors.Sum(t => t.Length)}B.");
            }
            using var stream = File.OpenRead(Path.Combine(Local($"stage-{stages - 1}-0"), "result.bin"));
            ActivationStream.ValidateHeader(stream, blocks, (long)limits.MaxActivationMiB << 20);
            using var reader = new BinaryReader(stream);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int groups = 0, expected = 1, timestamp = -1;
            long rows = 0;
            double sum = 0;
            while (stream.Position < stream.Length)
            {
                if (reader.ReadInt32() != (grid ? 2 : 1) || reader.ReadInt32() != 1 || reader.ReadInt32() != 2)
                    throw new InvalidDataException("Unexpected visual feature type.");
                int patches = reader.ReadInt32();
                if (patches <= 0 || patches > maxPatches || !video && patches != maxPatches ||
                    reader.ReadInt32() != tower.HiddenSize)
                    throw new InvalidDataException("Unexpected visual feature shape.");
                rows += patches;
                int length = checked(patches * tower.HiddenSize * sizeof(float));
                byte[] data = reader.ReadBytes(length);
                if (data.Length != length) throw new InvalidDataException("Truncated visual features.");
                foreach (float x in MemoryMarshal.Cast<byte, float>(data)) sum += x * x;
                hash.AppendData(data);
                if (grid)
                {
                    if (reader.ReadInt32() != 3 || reader.ReadInt32() != 1 || reader.ReadInt32() != 5 ||
                        checked(reader.ReadInt32() * reader.ReadInt32()) != patches || reader.ReadInt32() != groups)
                        throw new InvalidDataException("Invalid video grid.");
                    int count = reader.ReadInt32(), tenths = reader.ReadInt32();
                    if (count < 1 || count > (video ? geometry.VideoGroups(limits.VideoFramesPerPrompt) : 1) ||
                        groups > 0 && count != expected || (tenths >= 0) != video || tenths < timestamp)
                        throw new InvalidDataException("Invalid timestamp or group count.");
                    (timestamp, expected) = (tenths, count);
                    hash.AppendData(BitConverter.GetBytes(tenths));
                }
                groups++;
            }
            if (groups != expected || !(sum > 0) || !double.IsFinite(sum)) throw new InvalidDataException("Invalid output.");
            Console.WriteLine($"Visual prefix in {stages} stages {chain.Seconds:F3}s, {groups} groups, " +
                $"{rows} rows, RMS {Math.Sqrt(sum / (rows * tower.HiddenSize)):F6}.");
            return hash.GetHashAndReset();
        }
    }
}
