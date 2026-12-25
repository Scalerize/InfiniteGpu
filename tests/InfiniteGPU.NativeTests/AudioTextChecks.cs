using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static class AudioTextChecks
{
    private const string Audio = "audio-feature-extraction";
    private const string Text = "feature-extraction";
    private const string Joint = "zero-shot-audio-classification";

    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var source, var wave, .. var options] || options.Length > 1)
            throw new ArgumentException("Expected a checkpoint, WAV and optional new directory of isolated stages.");
        set_num_threads(1);
        using var hub = new HubClient(new RepositoryFixture(source));
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct), new(), ct);
        if (!catalog.Supports(Joint) || !catalog.Supports(Audio) || !catalog.Supports(Text))
            throw new InvalidDataException("Expected both encoders and a joint classification head.");
        CheckHeads(source, catalog.Index!);
        await CheckAudioOnlyAsync(source, ct);
        string? export = options.SingleOrDefault();
        if (export != null && (File.Exists(export) || Directory.Exists(export)))
            throw new ArgumentException("Use a new fixture directory.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-AudioText-");
        try
        {
            string[] labels = ["a person speaking", "a ringing alarm"];
            var audio = await CheckAsync(Audio, [""]);
            var text = await CheckAsync(Text, labels);
            var joint = await CheckAsync(Joint, [""]);
            if (audio.Keys.Overlaps(text.Keys) || !joint.Keys.SetEquals([.. audio.Keys, .. text.Keys, "logit_scale_a"]))
                throw new InvalidDataException("Overlapping, extraneous or missing projection tensors.");
            var scale = new SafeTensorArchive(source).Resolve("logit_scale_a");
            CheckScores(audio.Output[0], text.Output, labels, joint.Output[0], scale);
            Console.WriteLine($"PASS disjoint encoders, audio skips {joint.Bytes - audio.Bytes} B, " +
                $"text skips {joint.Bytes - text.Bytes} B of tensor payload.");

            async Task<Run> CheckAsync(string task, string[] texts)
            {
                var bundle = catalog.ForTask(task, 1);
                var layout = bundle.Layout!;
                var network = bundle.Network!;
                if (catalog.ForCatalog().ForTask(task, 1).Network != network)
                    throw new InvalidDataException("Changed cached projection path.");
                var limits = new PipelineRuntimeLimits();
                var job = new PipelineJob(bundle.Repository, bundle.Revision, task, 0, [], [], 1, PipelineBundle.Runtime, limits);
                var grid = network.Windows!;
                int labelCount = task == Joint ? labels.Length : 0;
                long binaryBytes = task == Text ? 0 : new FileInfo(wave).Length;
                var scratch = grid.Workspace(labelCount, 0, limits.MaxEmbeddingTokens);
                if (task == Text)
                {
                    if (grid.AudioWorkspace(int.MaxValue, 1) != 0 || network.SampleRate != 0)
                        throw new InvalidDataException("A text-only stage reserved an audio processor.");
                }
                else
                {
                    var worker = Configuration.ReadOrDefault<AudioPatchSettings>(source, "preprocessor_config.json");
                    if (grid.Filter != worker || network.SampleRate != worker.SamplingRate)
                        throw new InvalidDataException("Inconsistent acoustic processor in the catalog.");
                    var waveform = WaveformBudget.Estimate(binaryBytes, network.SampleRate, limits.MaxAudioInputSeconds,
                        limits.MinSampleRateHz, limits.MaxSampleRateHz, windowSamples: grid.AudioWindow(limits.SpeechFrameTile));
                    long filter = grid.AudioWorkspace(waveform.Samples, limits.SpeechFrameTile);
                    if (filter != worker.Workspace(waveform.Samples, grid.Fusion, limits.SpeechFrameTile) || filter <= 0)
                        throw new InvalidDataException("The scheduler missed the spectrogram tile.");
                    scratch[0] += waveform.BufferBytes + filter;
                    Console.WriteLine($"  {worker.SamplingRate} Hz, STFT {limits.SpeechFrameTile} rows, {filter} B.");
                }
                if (scratch.Length != network.Blocks || scratch.Any(n => n <= 0))
                    throw new InvalidDataException("Inconsistent projection workspace.");
                if (grid.TransferBytes(network.Blocks - 1, labelCount, limits.MaxEmbeddingTokens) != 0)
                    throw new InvalidDataException("Expected no transfer at the terminal layer.");
                if (task != Audio)
                {
                    int first = task == Text ? 0 : grid.Depth + 1;
                    long bytesPerToken = grid.TransferBytes(first, labelCount, 2) - grid.TransferBytes(first, labelCount, 1);
                    if (bytesPerToken != (long)grid.TextWidth * sizeof(float) * Math.Max(1, labelCount))
                        throw new InvalidDataException("Wrong number of text rows in the transfer plan.");
                }
                var expected = bundle.Index!.Where(t => network.Includes(t.Name, new(0, network.Blocks))).ToArray();
                var keys = expected.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
                long bytes = expected.Sum(t => t.Length);
                var reference = await ForwardAsync(1);
                var actual = await ForwardAsync(3);
                if (!reference.Select(r => r.GetRawText()).SequenceEqual(actual.Select(r => r.GetRawText())))
                    throw new InvalidDataException("Changed projection or classification after partitioning.");
                Console.WriteLine($"PASS {task}, {keys.Count} tensors, {bytes} B, {network.Blocks} blocks.");
                return new(actual, keys, bytes);

                async Task<JsonElement[]> ForwardAsync(int count)
                {
                    bool capture = count > 1 && export != null;
                    string root = capture ? Path.Combine(export!, task) : Path.Combine(temp.FullName, task, count.ToString());
                    var ranges = PipelinePlanner.PlaceBlocks(layout, 0, long.MaxValue, count, count, scratch);
                    var stages = ranges.Select(s => new PipelineStage(s.Range.Start, s.Range.Count,
                        s.MemoryBytes, s.DownloadBytes)).ToArray();
                    var names = new HashSet<string>();
                    var chains = texts.Select((value, row) =>
                    {
                        var input = new Dictionary<string, JsonElement>();
                        if (task == Text) input["text"] = JsonSerializer.SerializeToElement(value);
                        if (task == Joint) input["labels"] = JsonSerializer.SerializeToElement(labels);
                        return new OfflineStageChain(job, input, stages, 1, 1, capture && row == 0,
                            name => Directory.CreateDirectory(Path.Combine(root, row == 0 ? name : $"row-{row}-{name}")).FullName,
                            work => { if (task != Text) File.Copy(wave, Path.Combine(work, "input.audio")); });
                    }).ToArray();
                    var result = new JsonElement[chains.Length];
                    for (int i = 0; i < ranges.Length; i++)
                    {
                        var directory = Directory.CreateDirectory(Path.Combine(root, $"weights-stage-{i}"));
                        var range = ranges[i].Range;
                        await hub.MaterializeAsync(bundle, range, new(), directory.FullName, ct);
                        var archive = new SafeTensorArchive(directory.FullName);
                        if (archive.Tensors.Any(t => !network.Includes(t.Name, range) || !names.Add(t.Name)) ||
                            File.Exists(Path.Combine(directory.FullName, "tokenizer.json")) != network.UsesTokenizer(range) ||
                            File.Exists(Path.Combine(directory.FullName, "preprocessor_config.json")) != (i == 0 && task != Text))
                            throw new InvalidDataException("A stage received unused tensors or metadata.");
                        for (int j = 0; j < chains.Length; j++)
                        {
                            long before = chains[j].ActivationBytes;
                            var output = chains[j].Run(i, directory.FullName, false, ct);
                            long transferred = chains[j].ActivationBytes - before;
                            long bound = grid.TransferBytes(range.End - 1, labelCount, limits.MaxEmbeddingTokens);
                            if (transferred > bound || task != Text && range.End <= grid.Depth + 1 && transferred != bound)
                                throw new InvalidDataException("Observed payload differs from the window transfer budget.");
                            if (i == ranges.Length - 1)
                                result[j] = output.Json ?? throw new InvalidDataException("Missing embedding result.");
                        }
                    }
                    if (!keys.SetEquals(names)) throw new InvalidDataException("Lost model parameters.");
                    using var process = Process.GetCurrentProcess();
                    Console.WriteLine($"  {task} x{chains.Length}, {ranges.Length} stages, {chains.Sum(c => c.Seconds):F3}s " +
                        $"process peak {process.PeakWorkingSet64 >> 20} MiB");
                    return result;
                }
            }
        }
        finally { temp.Delete(true); }
    }

    private sealed record Run(JsonElement[] Output, HashSet<string> Keys, long Bytes);

    private static async Task CheckAudioOnlyAsync(string source, CancellationToken ct)
    {
        var reduced = new RepositoryFixture.Snapshot(RepositoryFixture.Repository, RepositoryFixture.Revision,
            source, name => name is not ("tokenizer.json" or "vocab.txt" or "vocab.json" or "merges.txt" or
                "spiece.model" or "tokenizer.model" or "sentencepiece.model" or "sentencepiece.bpe.model"));
        using var hub = new HubClient(new RepositoryFixture(reduced));
        var catalog = await hub.InspectAsync(reduced.Repository, reduced.Revision, ct);
        if (catalog.Program?.Tasks is not [Audio] || catalog.ForCatalog().ForTask(Audio, 1).Network!.Windows!.WithText)
            throw new InvalidDataException("A missing tokenizer should only disable the text tower.");
        Console.WriteLine("PASS audio encoder without a tokenizer.");
    }

    private static void CheckHeads(string source, WeightSlice[] index)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "config.json")));
        var embeddings = TensorSchema.Bind(config.RootElement, index.Where(t => t.Name != "logit_scale_a").ToArray());
        if (embeddings.Program.Supports(Joint) || !embeddings.Program.Supports(Text) || !embeddings.Program.Supports(Audio))
            throw new InvalidDataException("A missing classifier should leave both projections usable.");
        var audioOnly = index.Where(t => !t.Name.StartsWith("text_", StringComparison.Ordinal) &&
            !t.Name.StartsWith("logit_", StringComparison.Ordinal)).ToArray();
        var audio = TensorSchema.Bind(config.RootElement, audioOnly);
        if (audio.Program.Tasks is not [Audio] || audio.Network.Windows?.ProjectionWidth != embeddings.Network.Windows?.ProjectionWidth)
            throw new InvalidDataException("Unexpected capabilities for a standalone audio projection.");
        try { TensorSchema.Bind(config.RootElement, audioOnly.Where(t => t.Name != "audio_projection.linear2.weight").ToArray()); }
        catch (NotSupportedException)
        {
            Console.WriteLine("PASS separate projections without logit scale and validation of standalone audio weights.");
            return;
        }
        throw new InvalidDataException("Accepted a broken standalone projection.");
    }

    private static void CheckScores(JsonElement audio, JsonElement[] text, string[] labels, JsonElement joint, WeightSlice scale)
    {
        using var stream = File.OpenRead(scale.File);
        stream.Position = scale.Offset;
        using var reader = new BinaryReader(stream);
        double factor = Math.Exp(scale.DType switch
        {
            "F32" => reader.ReadSingle(), "F16" => (float)reader.ReadHalf(),
            "BF16" => BitConverter.Int32BitsToSingle(reader.ReadUInt16() << 16),
            _ => throw new InvalidDataException("Unexpected logit scale storage.")
        });
        double[] a = Values(audio);
        var logits = text.Select(t => Values(t)).Select(v => v.Length == a.Length
            ? a.Zip(v, (x, y) => x * y).Sum() * factor : double.NaN).ToArray();
        double maximum = logits.Max(), total = logits.Sum(x => Math.Exp(x - maximum)), error = 0;
        var scores = joint.EnumerateArray().ToDictionary(v => v.GetProperty("label").GetString()!,
            v => v.GetProperty("score").GetDouble());
        for (int i = 0; i < labels.Length; ++i)
            error = Math.Max(error, Math.Abs(scores[labels[i]] - Math.Exp(logits[i] - maximum) / total));
        if (!(error <= 1e-5)) throw new InvalidDataException("Independent projections disagree with joint logits.");
        Console.WriteLine($"PASS {a.Length} normalized coordinates, joint classification error {error:E3}.");

        static double[] Values(JsonElement value)
        {
            double[] items = value.GetArrayLength() > 0 ? value.EnumerateArray().Select(i => i.GetDouble()).ToArray() : [];
            if (!(Math.Abs(items.Sum(x => x * x) - 1) <= 1e-5)) throw new InvalidDataException("Invalid unit projection.");
            return items;
        }
    }
}
