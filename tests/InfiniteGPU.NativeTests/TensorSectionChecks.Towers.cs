using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.HubTests;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class TensorSectionChecks
{
    private static async Task VerifyTowersAsync(string model)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Towers-");
        try
        {
            string source = root.CreateSubdirectory("source").FullName;
            if (model is "clip" or "xclip" or "siglip")
                new ImageClassificationFixture().Contrastive(source, model == "xclip", model == "siglip",
                    model != "clip", tokenizer: true, factor: 16);
            else new PairFixture().Write(source, model != "bart", model == "t5-layer-bias");
            using var hub = new HubClient(new RepositoryFixture(source));
            var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, default), new(), default);
            var layout = bundle.Layout ?? throw new InvalidDataException("Missing checkpoint layout.");
            var network = layout.Network;
            VerifyBudget(layout);
            var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 2 };
            string task = network.Contrastive?.LabelTask ?? "text-classification";
            var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 1,
                PipelineBundle.Runtime, limits);
            string full = root.CreateSubdirectory("model").FullName;
            await hub.MaterializeAsync(bundle, new(0, network.Blocks), new(), full, default);
            using var weights = new ModelWeights(new SafeTensorArchive(full), default);
            if (network.Contrastive is { } pair)
            {
                await VerifyAsync(1, pair.Vision.Layers, "visual");
                await VerifyAsync(pair.Bridge + 1, pair.Text.Layers, "labels");
            }
            else if (network.SequenceClassifier != null) await VerifyAsync(1, network.Layers, "classifier");
            else throw new InvalidDataException("Expected a sequence classifier or two contrastive towers.");

            async Task VerifyAsync(int first, int layers, string name)
            {
                var test = root.CreateSubdirectory(name);
                var head = Head with { First = first + layers, Count = network.Blocks - first - layers };
                PipelineStage[] whole =
                    [Stem with { Count = first }, Layer with { First = first, Count = layers }, head];
                var partition = new List<PipelineStage> { whole[0] };
                for (int block = first; block < head.First; ++block)
                {
                    var (_, heads, expansion) = network.SectionShape(block);
                    bool paired = network.PairedAttention(block);
                    int total = paired ? 2 * heads : heads;
                    if (layout.TensorUnits(block, true) != total || layout.TensorUnits(block, false) != expansion)
                        throw new InvalidDataException($"Incompatible {model} dimensions in block {block}.");
                    Split(true, 0, heads, total, 1);
                    if (paired)
                    {
                        RejectCrossing(layout, block, heads);
                        Split(true, heads, heads, total, heads - 1);
                    }
                    Split(false, 0, expansion, expansion, expansion / 3);

                    void Split(bool attention, int offset, int units, int size, int cut)
                    {
                        partition.Add(Layer with { First = block, Tensor = new(attention, offset, cut, size) });
                        partition.Add(Layer with { First = block, Tensor = new(attention, offset + cut, units - cut, size) });
                    }
                }
                partition.Add(head);
                PipelineStage[] sections = [.. partition];
                var chain = new PipelineParameters(job, new()
                {
                    ["labels"] = JsonSerializer.SerializeToElement(new[] { "red", "green", "blue" })
                }, new PipelinePartition(whole));
                var input = new StageContext(test.CreateSubdirectory("input").FullName, full, weights, chain, limits, default);
                WriteTower(input, network.Contrastive, name);
                File.Copy(input.OutputPath, Path.Combine(test.FullName, "input.activation"));
                Execute(test.FullName, full, whole, 1);
                string final = input.OutputPath;
                for (int i = 1; i < sections.Length - 1; ++i)
                {
                    var worker = test.CreateSubdirectory($"worker-{i}");
                    string path = worker.CreateSubdirectory("model").FullName;
                    var stage = sections[i];
                    var part = stage.Tensor!;
                    var section = new TensorSection(part.Attention, part.First, part.Count, part.Total);
                    var range = new LayerRange(stage.First, 1) { Section = section };
                    await hub.MaterializeAsync(bundle, range, new(), path, default);
                    long bytes = new SafeTensorArchive(path).Tensors.Sum(t => t.Length);
                    if (bytes != layout.TensorBytes(stage.First, section).Transfer)
                        throw new InvalidDataException("Tower section storage differs from its reservation.");
                    File.Copy(final, Path.Combine(worker.FullName, "input.activation"));
                    Execute(worker.FullName, path, sections, i);
                    final = Path.Combine(worker.FullName, "result.bin");
                }
                var terminal = input with { Parameters = chain with { Partition = new(whole, 2) } };
                float error = Compare(terminal, Path.Combine(test.FullName, "result.bin"), final, name);
                if (!(error <= 5e-5f)) throw new InvalidDataException($"Divergent {model} {name}, error {error}.");
                Console.WriteLine($"PASS {model} {name}, {sections.Length - 2} sections, max error {error:G6}.");

                void Execute(string folder, string checkpoint, PipelineStage[] stages, int index)
                {
                    var parameters = chain with { Partition = new(stages, index) };
                    var reply = PipelineRunner.RunModel(folder, checkpoint, parameters, limits, 1, default);
                    if (!reply.Ok || reply.Format != "igpa") throw new InvalidDataException("Missing tower activation.");
                }
            }
        }
        finally { root.Delete(true); }
    }

    private static void VerifyBudget(PipelineLayout layout)
    {
        var network = layout.Network;
        const int labels = 3;
        var budget = new GenerationBudget(network.Positions, 1, 2) { Labels = labels };
        long[] Workspace(int tile) => network.PatchVideo?.Workspace(tile, 0, 0) ??
            network.Contrastive?.Workspace(tile, labels, 0, 0) ??
            PipelinePlanner.EstimateWorkspace(layout, network.Positions, 1, 1, 0);
        long? Transfer(int block) => network.PatchVideo?.TransferBytes(block) ??
            network.Contrastive?.TransferBytes(block, labels) ?? 0;
        long disk = layout.MetadataBytes + (network.PatchVideo != null ? 96 : network.Contrastive == null ? 64 : 16) * 1024;
        var device = new PipelineDevice(Guid.NewGuid(), 4L << 20, disk, 20, 200, 1, false)
            { SupportsTensorSections = true };
        var planner = new DevicePlanner(layout, 1 << 20, Workspace(2), [device], 0, 0);
        var plan = planner.PlanWithTiles(0, 0, 64, 1, budget, Workspace, Transfer);
        foreach (var lease in plan.Stages)
        {
            var stage = lease.Stage;
            if (stage.DownloadBytes > disk || stage.MemoryBytes > device.MemoryBytes)
                throw new InvalidDataException("Tower budget exceeded.");
            if (stage.Range.Section is not { } slice) continue;
            var price = layout.TensorBytes(stage.Range.Start, slice);
            if (stage.DownloadBytes != layout.MetadataBytes + price.Transfer ||
                stage.MemoryBytes <= layout.MetadataBytes + price.Resident + (1 << 20))
                throw new InvalidDataException("Missing tower weight or workspace reservation.");
        }
        for (int i = 1; i < network.Blocks - 1; ++i)
        {
            if (i == network.Contrastive?.Bridge || layout.Blocks[i].Transfer + layout.MetadataBytes <= disk) continue;
            var parts = plan.Stages.Where(x => x.Stage.Range.Start == i).Select(x => x.Stage.Range.Section).ToArray();
            if (!parts.Any(p => p is { Attention: true }) || !parts.Any(p => p is { Attention: false }) ||
                network.PairedAttention(i) && !parts.Any(p => p?.Second(true) == true))
                throw new InvalidDataException($"Missing constrained tower sections for block {i}.");
        }
    }

    private static void RejectCrossing(PipelineLayout layout, int block, int heads)
    {
        try { layout.TensorBytes(block, new(true, heads - 1, 2, 2 * heads)); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Attention and cross-attention were joined into one section.");
    }

    private static void WriteTower(StageContext input, ContrastiveGeometry? pair, string name)
    {
        using var output = new ActivationStream(input, true);
        using var scope = NewDisposeScope();
        if (pair == null)
        {
            foreach (int length in new[] { 5, 4 })
            {
                var positions = arange(length * Width, dtype: ScalarType.Float32).view(1, length, Width);
                output.Write(positions.cos(), positions.sin());
            }
        }
        else if (name == "visual") output.Write(Rows(pair.Frames, pair.Vision.Positions, pair.Vision.Width));
        else
        {
            int n = pair.Sigmoid ? pair.Text.Positions : 5;
            var prompts = pair.Video ? Rows(1, pair.Vision.Positions - 1, pair.Projection) : zeros(1);
            output.Write(Rows(3, n, pair.Text.Width), ones(1, pair.Projection), prompts,
                tensor(new long[] { n - 1, n - 1, n - 1 }));
        }

        static Tensor Rows(int count, int rows, int width) =>
            arange(count * rows * width, dtype: ScalarType.Float32).view(count, rows, width).cos();
    }

    private sealed class PairFixture : SyntheticCheckpoint
    {
        internal void Write(string folder, bool relative, bool individual)
        {
            string prefix = relative ? "transformer." : "model.";
            Add(prefix + "shared.weight", 32, Width);
            Stack(prefix + "encoder.", false);
            Stack(prefix + "decoder.", true);
            Linear("classification_head.dense", Width, Width);
            Linear("classification_head.out_proj", 3, Width);
            Save(folder, JsonSerializer.Serialize(new
            {
                model_type = relative ? "t5" : "bart", max_position_embeddings = 16,
                eos_token_id = 1, decoder_start_token_id = 2, encoder_attention_heads = Heads,
                decoder_attention_heads = relative ? Heads : 4, feed_forward_proj = "gated-silu",
                layer_norm_eps = 1e-5, label2id = new { neutral = 0, entailment = 1, contradiction = 2 }
            }), scale: 1f / MathF.Sqrt(Width));
            File.WriteAllText(Path.Combine(folder, "tokenizer.json"),
                """{"version":"1.0","model":{"type":"WordLevel","unk_token":"[UNK]","vocab":{"[UNK]":0,"red":1}}}""");

            void Stack(string path, bool decoder)
            {
                if (relative)
                {
                    Add(path + "final_layer_norm.weight", Width);
                    for (int i = 0; i < 2; ++i)
                    {
                        string block = $"{path}block.{i}.layer.";
                        if (i == 0 || individual) Add(block + "0.SelfAttention.relative_attention_bias.weight", 8, Heads);
                        Attention(block + "0.", "SelfAttention");
                        if (decoder) Attention(block + "1.", "EncDecAttention");
                        string feed = block + (decoder ? "2." : "1.");
                        Add(feed + "layer_norm.weight", Width);
                        Add(feed + "DenseReluDense.wi_0.weight", Expansion, Width);
                        Add(feed + "DenseReluDense.wi_1.weight", Expansion, Width);
                        Add(feed + "DenseReluDense.wo.weight", Width, Expansion);
                    }
                }
                else
                {
                    Add(path + "embed_positions.weight", 18, Width);
                    Norm(path + "layernorm_embedding", Width);
                    string block = path + "layers.0.";
                    Attention(block, "self_attn");
                    if (decoder) Attention(block, "encoder_attn");
                    Norm(block + "final_layer_norm", Width);
                    int neurons = decoder ? 256 : Expansion;
                    Linear(block + "fc1", neurons, Width);
                    Linear(block + "fc2", Width, neurons);
                }
            }

            void Attention(string layer, string kind)
            {
                string path = layer + kind + ".";
                if (relative)
                {
                    const int inner = 72;
                    Add(layer + "layer_norm.weight", Width);
                    foreach (string key in new[] { "q", "k", "v" }) Add(path + key + ".weight", inner, Width);
                    Add(path + "o.weight", Width, inner);
                }
                else
                {
                    Norm(layer + kind + "_layer_norm", Width);
                    foreach (string key in new[] { "q", "k", "v", "out" }) Linear(path + key + "_proj", Width, Width);
                }
            }
        }
    }
}
