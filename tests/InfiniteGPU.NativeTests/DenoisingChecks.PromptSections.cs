using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;

internal static partial class DenoisingChecks
{
    // Use the ordinary, independent PyTorch trajectories with both unpadded
    // UMT5 and fully padded T5, including shared and per-layer position tables.
    private static async Task PromptSectionsAsync(string videos, string cog, CancellationToken ct)
    {
        await NativeAsync(videos, ct, project: true);
        await JointAsync(cog, ct, project: true);
        Console.WriteLine("PASS projection slices, transfer and weight accounting, replay on fewer PCs, missing heads and accumulators.");
    }

    private static PipelineStage[] ProjectPromptStages(PipelineBundle bundle, PipelineStage[] ordinary)
    {
        var layout = bundle.Layout!;
        var path = layout.Network.Denoising!;
        if (!bundle.RequiresComponentRuntime || !path.TextSections || layout.TensorUnits(0, true) != 0 ||
            layout.TensorUnits(path.Denoise, true) != 0 || layout.TensorUnits(path.Denoise, false) != 0)
            throw new InvalidDataException("A video block other than the prompt encoder offered tensor sections.");
        var stages = new List<PipelineStage> { ordinary[0] };
        for (int block = 1; block <= path.TextLayers; block++)
        {
            Add(block, true, path.TextHeads);
            Add(block, false, path.TextExpansion);
        }
        stages.AddRange(ordinary[path.Denoise..]);
        var result = stages.ToArray();
        if (new PipelinePartition(result).ValidateStages() != ordinary.Length)
            throw new InvalidDataException("Projection intervals changed the logical block count.");
        InvalidPrompt(() => new PipelinePartition([result[0], .. result[2..]]).ValidateStages());
        InvalidPrompt(() => new PipelinePartition([.. result[..2], result[1], .. result[2..]]).ValidateStages());
        InvalidPrompt(() => new PipelinePartition([.. result[..2], .. result[3..]]).ValidateStages());
        InvalidPrompt(() => layout.TensorBytes(1, new(true, path.TextHeads - 1, 2, path.TextHeads)));
        InvalidPrompt(() => layout.TensorBytes(1, new(false, 0, path.TextExpansion + 1, path.TextExpansion)));
        InvalidPrompt(() => layout.TensorBytes(path.Denoise, new(false, 0, 1, 1)));
        InvalidPrompt(() => HubClient.StageFiles(bundle with { RequiresComponentRuntime = false },
            new LayerRange(1, 1) { Section = new(true, 0, 1, path.TextHeads) }));
        if (path.Joint != null && layout.Network.PackedRows == null)
            CheckProjectedPlacement(layout);
        return result;

        void Add(int block, bool attention, int total)
        {
            int step = layout.TensorStep(block, attention);
            if (layout.TensorUnits(block, attention) != total || step == 0 || total < 2 * step)
                throw new InvalidDataException("A complete T5 projection was not available.");
            int first = Math.Max(1, total / (attention ? 2 : 3) / step) * step;
            stages.Add(ordinary[block] with { Tensor = new(attention, 0, first, total) });
            stages.Add(ordinary[block] with { Tensor = new(attention, first, total - first, total) });
        }
    }

    private static void CheckPromptStage(PipelineBundle bundle, PipelineJob job, Dictionary<string, JsonElement> inputs,
        PipelineStage[] stages, int i, LayerRange range, SafeTensorArchive archive, string work, string model,
        string previous, CancellationToken ct)
    {
        var part = range.Section!;
        var path = bundle.Network!.Denoising!;
        string prefix = $"text_encoder.encoder.block.{range.Start - 1}.layer.";
        string norm = prefix + (part.Attention ? "0." : "1.") + "layer_norm.weight";
        bool final = range.Start == path.TextLayers && !part.Attention && part.Ends;
        if (archive.Tensors.Sum(t => t.Length) != bundle.Layout!.TensorBytes(range.Start, part).Transfer ||
            !archive.Contains(norm) || archive.Contains("text_encoder.encoder.final_layer_norm.weight") != final ||
            archive.Tensors.Any(t => t.Name != norm && t.Name != "text_encoder.encoder.final_layer_norm.weight" &&
                !t.Name.Contains(part.Attention ? ".SelfAttention." : ".DenseReluDense.", StringComparison.Ordinal)))
            throw new InvalidDataException("A text projection received weights from another operation.");
        if (part.Attention)
        {
            long rows = (long)bundle.Layout.TensorHeadWidth(range.Start) * part.Count;
            foreach (string key in new[] { "q", "k", "v" })
                if (Shape("0.SelfAttention." + key)[0] != rows) throw new InvalidDataException("Missing attention head.");
            if (Shape("0.SelfAttention.o")[1] != rows ||
                archive.Tensors.Single(t => t.Name.EndsWith(DenoisingStack.Bias, StringComparison.Ordinal)).Dimensions[1] != part.Count)
                throw new InvalidDataException("Mismatched output projection or position table.");
        }
        else if (Shape("1.DenseReluDense.wo")[1] != part.Count ||
            archive.Tensors.Any(t => t.Name.Contains(".DenseReluDense.wi", StringComparison.Ordinal) && t.Dimensions[0] != part.Count))
            throw new InvalidDataException("Mismatched feed-forward channels.");

        if (i is not (1 or 2)) return;
        byte[] source = File.ReadAllBytes(previous);
        var parameters = new PipelineParameters(job, inputs, new PipelinePartition(stages, i));
        if (i == 1) parameters = parameters with { Pipeline = job with { Runtime = PipelineBundle.Runtime } };
        else
        {
            // Keep a valid boundary number, remove one of the two partial sums.
            int count = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(9));
            BinaryPrimitives.WriteInt32LittleEndian(source.AsSpan(9), count - 1);
        }
        File.WriteAllBytes(Path.Combine(work, "input.activation"), source);
        InvalidPrompt(() => PipelineRunner.RunModel(work, model, parameters, job.Limits!, 1, ct));

        long[] Shape(string name) => archive.Tensors.Single(t => t.Name == prefix + name + ".weight").Dimensions;
    }

    private static void InvalidPrompt(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("An incompatible text section was accepted.");
    }
}
