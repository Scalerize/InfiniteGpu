using System.Buffers.Binary;
using System.Diagnostics;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    /// <summary>Compare hidden rows while only a prefix of a large checkpoint is locally available.</summary>
    internal static async Task PrefixAsync(string source, string header, string weights, string task, string input, int layers)
    {
        set_num_threads(2);
        var (slices, config, layout) = Inspect(source, header, task, activation: input);
        if (layers < 2 || layers >= config.NumHiddenLayers) throw new ArgumentOutOfRangeException(nameof(layers));
        var index = slices.ToDictionary(s => s.Name);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Media-Prefix-");
        try
        {
            var paths = new[] { temp.CreateSubdirectory("leader").FullName, temp.CreateSubdirectory("peer").FullName };
            File.Copy(input, Path.Combine(paths[0], MediaInput.FileName(0, 0)));
            File.Copy(Path.Combine(source, "tokenizer.json"), Path.Combine(paths[0], "tokenizer.json"));
            var descriptor = new MediaInput(layout, 1, new FileInfo(input).Length);
            var prompt = layout.ResolveText(null);
            var work = new Workload(layout.Positions, 1, InferenceOnly: true,
                WeightBytes: config.Dtype == "bfloat16" ? 2 : 4)
            {
                StreamWeights = true, LeaderMediaFileBytes = descriptor.Bytes
            };
            LayerRange[] ranges = [new(0, layers / 2), new(layers / 2, layers - layers / 2)];
            var sources = new SafeTensorArchive[2];
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < ranges.Length; i++)
            {
                var stage = new StageDefinition(config, work, ranges[i]);
                var assigned = WeightLayout.ForStage(config.Shape, ranges[i], false).Select(expected =>
                {
                    var slice = index[expected.Name];
                    slice.Validate(expected);
                    return slice;
                }).OrderBy(s => s.Offset).ToArray();
                await StageAsync(assigned, paths[i], stage.PeakBytes);
                sources[i] = new(paths[i]);
                Console.WriteLine($"Prefix {ranges[i].Start}+{ranges[i].Count}: {assigned.Length} tensors, " +
                    $"{assigned.Sum(t => t.Length)} assigned bytes");
            }
            Console.WriteLine($"Staging {timer.Elapsed.TotalSeconds:F2}s");
            var union = new Union(sources.SelectMany(s => s.Tensors).ToDictionary(s => s.Name));
            int[] ids;
            using (var tokenizer = new ProjectedPromptTokenizer(paths[0], new(config, work, ranges[0]), [descriptor]))
                ids = tokenizer.Encode(prompt);
            work = work with { ContextTokens = ids.Length };
            var reference = await Forward([new(0, layers)], [union], ids.Length);
            int tile = Math.Max(1, (ids.Length + 3) / 4);
            var chunked = await Forward([new(0, layers)], [union], tile);
            var split = await Forward(ranges, sources, tile);
            if (!split.AsSpan().SequenceEqual(chunked))
                throw new InvalidDataException("A layer cut changed hidden rows at equal prefill length.");
            if (reference.Length != split.Length || split.Length != ids.Length * layout.Width)
                throw new InvalidDataException("Incomplete hidden rows.");
            double error = 0, scale = 0, max = 0;
            for (int i = 0; i < split.Length; i++)
            {
                double d = reference[i] - split[i];
                max = Math.Max(max, Math.Abs(d));
                error += d * d;
                scale += reference[i] * reference[i];
            }
            double relative = Math.Sqrt(error / scale);
            if (!double.IsFinite(relative) || relative > (work.WeightBytes == 2 ? .01 : 1e-4))
                throw new InvalidDataException($"Changed hidden rows after layer and token cuts ({relative:E3}).");
            Console.WriteLine($"PASS {layers} of {config.NumHiddenLayers} layers, {ids.Length} x {layout.Width} hidden rows, " +
                $"layer cut exact, chunk relative L2 {relative:E3}, max absolute {max:E3}");

            async Task<float[]> Forward(LayerRange[] parts, IWeights[] files, int chunk)
            {
                var assignment = work with { ChunkTokens = chunk };
                var definition = new StageDefinition(config, assignment, parts[0]);
                using var tokenizer = new ProjectedPromptTokenizer(paths[0], definition, [descriptor]);
                if (!ids.SequenceEqual(tokenizer.Encode(prompt))) throw new InvalidDataException("Prompt changed.");
                var stages = new List<DecoderStage>();
                try
                {
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var current = definition with { Layers = parts[i] };
                        stages.Add(new(current, files[i], current.PeakBytes));
                    }
                    tokenizer.Attach(stages[0]);
                    var session = Guid.NewGuid();
                    var output = new float[ids.Length * layout.Width];
                    timer.Restart();
                    for (int first = 0; first < ids.Length; first += chunk)
                    {
                        int n = Math.Min(chunk, ids.Length - first);
                        float[]? hidden = null;
                        foreach (var stage in stages)
                        {
                            var request = new DecoderRequest(DecoderOp.Decode, session, first,
                                Tokens: hidden == null ? ids[first..(first + n)] : null, Activations: hidden);
                            hidden = (await stage.RunAsync(request, default)).Activations ??
                                throw new InvalidDataException("A prefix must emit hidden rows.");
                        }
                        hidden!.CopyTo(output, first * layout.Width);
                    }
                    var elapsed = timer.Elapsed.TotalSeconds;
                    foreach (var stage in stages) await stage.RunAsync(new(DecoderOp.Release, session), default);
                    using var process = Process.GetCurrentProcess();
                    Console.WriteLine($"{parts.Length} stages, {chunk}-token chunks, {elapsed:F3}s, " +
                        $"process peak {process.PeakWorkingSet64 >> 20} MiB");
                    return output;
                }
                finally { foreach (var stage in stages) await stage.DisposeAsync(); }
            }
        }
        finally { temp.Delete(true); }

        async Task StageAsync(WeightSlice[] selected, string path, long budget)
        {
            await using var file = new FileStream(weights, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            byte[] metadata = await File.ReadAllBytesAsync(header);
            byte[] prefix = new byte[8 + metadata.Length];
            await file.ReadExactlyAsync(prefix);
            if (BinaryPrimitives.ReadInt64LittleEndian(prefix) != metadata.Length ||
                !prefix.AsSpan(8).SequenceEqual(metadata) || selected.Any(s => s.Offset + s.Length > file.Length))
                throw new InvalidDataException("The selected prefix is unavailable or has different metadata.");
            await using var staged = await StageArchive.CreateAsync(path, selected, budget, default);
            var buffer = GC.AllocateUninitializedArray<byte>(1 << 20);
            foreach (var item in selected)
            {
                file.Position = item.Offset;
                for (long left = item.Length; left > 0;)
                {
                    var bytes = buffer.AsMemory(0, (int)Math.Min(left, buffer.Length));
                    await file.ReadExactlyAsync(bytes);
                    await staged.Stream.WriteAsync(bytes);
                    left -= bytes.Length;
                }
            }
            staged.Complete();
        }
    }

    private sealed class Union(Dictionary<string, WeightSlice> slices) : IWeights
    {
        public WeightSlice Resolve(string name) => slices[name];
    }
}
