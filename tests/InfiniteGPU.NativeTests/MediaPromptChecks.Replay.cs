using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    private static int VideoFrames(string task) => task == "video-text-to-text"
        ? new InfiniteGPU.Contracts.Models.PipelineRuntimeLimits().VideoFramesPerPrompt : 0;

    private static (WeightSlice[] Slices, DecoderConfig Decoder, MediaLayout Layout) Inspect(
        string source, string headers, string task, int? videoFrames = null, string? activation = null,
        InfiniteGPU.Contracts.Models.PipelineRuntimeLimits? limits = null)
    {
        var slices = MixedPrecisionChecks.Headers(source, headers);
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "config.json")));
        var binding = TensorSchema.Bind(config.RootElement, slices);
        var network = binding.Network;
        var markers = HybridInference.ReadMarkers(source);
        if (network.GridPrompt is { } grid)
            return (slices, binding.Decoder ?? throw new InvalidDataException("A grid needs its paired decoder."),
                MediaLayout.ForGrid(grid, task == "video-text-to-text", markers));
        if (network.Gated is { VisionConfig: { } vision } gated)
            network = network with { Gated = gated with { VisionConfig = AxialProcessor.Load(source).Apply(vision) } };
        var layout = network.Hybrid is { } path
            ? MediaLayout.ForHybrid(path.Model.ForTask(task, 2), markers)
            : ProjectionLayout(network.Gated!, videoFrames ?? VideoFrames(task), activation, limits);
        var decoder = network.Hybrid != null ? DecoderConfig.FromHybrid(config.RootElement, slices) :
            DecoderConfig.FromGated(network.Gated!.TextConfig, slices);
        return (slices, decoder, layout);
    }

    private static string[] ProjectionFiles(string input)
    {
        if (!Directory.Exists(input)) return input.Split('|');
        int parts = Directory.GetFiles(input, "input.0.*.activation").Length;
        if (parts == 0) throw new InvalidDataException("Expected at least one projected activation.");
        return Enumerable.Range(0, parts).Select(i => Path.Combine(input, MediaInput.FileName(0, i))).ToArray();
    }

    private static MediaFile[] StageMedia(string root, string[] paths) => paths.Select((path, i) =>
    {
        string file = MediaInput.FileName(0, i);
        File.Copy(path, Path.Combine(root, file));
        using var stream = File.OpenRead(path);
        return new MediaFile(file, stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }).ToArray();

    /// <summary>Replay a real projection and tokenizer before the rest of the checkpoint is downloaded.</summary>
    internal static void Replay(string source, string headers, string task, string input, string? text)
    {
        set_num_threads(1);
        var parts = ProjectionFiles(input);
        var (_, decoder, layout) = Inspect(source, headers, task, activation: parts[0]);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Activation-Replay-");
        try
        {
            string root = temp.FullName;
            var files = StageMedia(root, parts);
            string tokenizerPath = Path.Combine(root, "tokenizer.json");
            if (LocalVocabulary.JsonPath(source) is { } path) File.Copy(path, tokenizerPath);
            else File.WriteAllBytes(tokenizerPath, LocalVocabulary.Build(source, vocabularySize: decoder.VocabSize));
            var prompt = MediaPrompt.Create(layout, text, files);
            const int chunk = 7;
            var work = new Workload(layout.Positions, Math.Min(layout.Positions, chunk), InferenceOnly: true)
                { LeaderMediaFileBytes = files.Sum(f => f.Bytes) };
            var leader = new StageDefinition(decoder, work, new(0, 1));
            var descriptor = MediaInput.Describe(leader, prompt);
            using var reader = new ProjectedMedia(root, 0, descriptor, work.ContextTokens);
            var spans = reader.Index(default);
            foreach (var precision in new[] { ScalarType.Float32, ScalarType.BFloat16 })
            {
                using var tokenizer = new ProjectedPromptTokenizer(root, leader, [descriptor]);
                var ids = tokenizer.Encode(prompt.Text);
                if (layout.Delimiters != null)
                    CheckCoordinates(spans, layout, ids, tokenizer.Coordinates, work.ChunkTokens);
                var session = Guid.NewGuid();
                int frame = 0, loaded = 0, index = 0;
                for (int position = 0; position < ids.Length; position += work.ChunkTokens)
                {
                    using var scope = NewDisposeScope();
                    int count = Math.Min(ids.Length - position, work.ChunkTokens);
                    var rows = zeros([count, layout.Width], precision);
                    tokenizer.Apply(new(DecoderOp.Decode, session, position, Tokens: ids[position..(position + count)]), rows, default);
                    var reference = zeros([count, layout.Width], ScalarType.Float32);
                    for (int j = 0; j < count; ++j)
                    {
                        if (ids[position + j] != layout.Token) continue;
                        var span = spans[frame];
                        int take = Math.Min(span.Rows - index, count - j);
                        using var stream = File.OpenRead(parts[span.Part]);
                        stream.Position = span.Offset + (long)index * layout.Width * sizeof(float);
                        stream.ReadExactly(reference.narrow(0, j, take).bytes);
                        loaded += take;
                        j += take - 1;
                        index += take;
                        if (index == span.Rows) { frame++; index = 0; }
                    }
                    if (!rows.bytes.SequenceEqual(reference.to(precision).bytes))
                        throw new InvalidDataException("A projected row changed during prefill.");
                }
                tokenizer.Release(session);
                if (frame != spans.Length || index != 0) throw new InvalidDataException("Lost projected rows.");
                Console.WriteLine($"PASS {task} {precision} {loaded} x {layout.Width} in {ids.Length} tokens " +
                    $"across {(ids.Length + work.ChunkTokens - 1) / work.ChunkTokens} chunks, byte-exact");
            }
        }
        finally { temp.Delete(true); }
    }

    private static void CheckCoordinates(MediaSpan[] frames, MediaLayout layout, int[] ids, RotaryGridMap? map, int chunk)
    {
        if (map == null || layout.Delimiters is not { } pair)
            throw new InvalidDataException("Missing rotary grid map.");
        int frame = 0, index = 0, origin = 0;
        for (int first = 0; first < ids.Length; first += chunk)
        {
            int count = Math.Min(chunk, ids.Length - first);
            var actual = map.Read(first, count);
            for (int j = 0; j < count; ++j)
            {
                int position = first + j;
                int y = 0, x = 0, step = 1;
                if (ids[position] == layout.Token)
                {
                    if (frame >= frames.Length || index == 0 && (position == 0 || ids[position - 1] != pair.Start))
                        throw new InvalidDataException("Unexpected projected grid start.");
                    int height = frames[frame].Height / layout.Merge, width = frames[frame].Width / layout.Merge;
                    y = Math.DivRem(index, width, out x);
                    step = 0;
                    if (++index == frames[frame].Rows)
                    {
                        if (position + 1 >= ids.Length || ids[position + 1] != pair.End)
                            throw new InvalidDataException("Missing projected grid end.");
                        step = Math.Max(height, width);
                        frame++;
                        index = 0;
                    }
                }
                if (actual[3 * j] != origin || actual[3 * j + 1] != origin + y || actual[3 * j + 2] != origin + x)
                    throw new InvalidDataException("Incorrect rotary coordinate in a projected prompt.");
                origin += step;
            }
        }
        if (frame != frames.Length || index != 0) throw new InvalidDataException("Missing projected coordinates.");
    }
}
