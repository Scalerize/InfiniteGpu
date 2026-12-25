using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class ConvertedCheckpointChecks
{
    // Check native bytes against independently addressed values in the repository. The matrix may
    // be larger than memory, so sample its corners, interior and row boundaries without materializing it.
    private static void CompareSource(string source, PipelineBundle bundle, WeightSlice[] weights, SafeTensorArchive copy)
    {
        Span<byte> actual = stackalloc byte[8];
        Span<byte> expected = stackalloc byte[8];
        var files = bundle.Files.ToDictionary(f => f.Name);
        foreach (var group in weights.GroupBy(t => t.File))
        {
            using var raw = File.OpenRead(Path.Combine(source, files[group.Key].Remote));
            foreach (var t in group)
            {
                var native = copy.Resolve(t.Name);
                using var output = File.OpenRead(native.File);
                int width = (int)TensorSource.ByteLength(t.DType, []);
                long n = t.Length / width;
                long stride = t.Dimensions.LastOrDefault(1L);
                foreach (long index in new[] { 0, 1, n / 2, n - 1, stride - 1, stride })
                {
                    if (index >= n) continue;
                    long sourceIndex = index;
                    if (t.SourceLayout?.Kernel == true)
                    {
                        long rows = t.Dimensions[0], columns = t.Dimensions[1];
                        long spatial = n / rows / columns;
                        long channel = index / spatial / columns, column = index / spatial % columns;
                        sourceIndex = (index % spatial * columns + column) * rows + channel;
                    }
                    long position = sourceIndex * width;
                    var remaining = expected[..width];
                    foreach (var part in t.SourceLayout!.Parts ?? [new TensorPart(t.Offset, t.Length)])
                    {
                        if (position >= part.Length) { position -= part.Length; continue; }
                        int count = (int)Math.Min(part.Length - position, remaining.Length);
                        raw.Position = part.Start + position;
                        raw.ReadExactly(remaining[..count]);
                        remaining = remaining[count..];
                        if (remaining.IsEmpty) break;
                        position = 0;
                    }
                    output.Position = native.Offset + index * width;
                    output.ReadExactly(actual[..width]);
                    Require(remaining.IsEmpty && actual[..width].SequenceEqual(expected[..width]),
                        "A converted value differs from the original source.");
                }
            }
        }
    }

    // Some encoder-only snapshots intentionally provide no text vocabulary. Compare numerical embeddings
    // and all hidden layers on in-range token IDs without importing a tokenizer from a different model.
    private static void CompareEncoder(string work, string original, PipelineJob spec, LayerRange[] ranges)
    {
        var config = Configuration.Read<EncoderConfiguration>(original);
        if (config.ModelType != "bert" || config.PositionEmbeddingType != "absolute") return;
        long[] ids = [1, 2, 3, 5, 8, 13];
        var window = new EncoderWindow(0, ids, new long[ids.Length], 0, ids.Length);
        using var mode = inference_mode();
        using var scope = NewDisposeScope();
        var reference = Run(original, new(0, config.Layers + 2), null);
        Tensor? result = null;
        foreach (var range in ranges)
            result = Run(Path.Combine(work, "pipeline" + range.Start), range, result);
        Require(result is not null && (reference - result).abs().max().item<float>() == 0,
            "Encoder hidden-state mismatch.");
        Console.WriteLine($"PASS {config.Layers} encoder layers, {ranges.Length} stages, {reference.numel()} identical values");

        Tensor Run(string directory, LayerRange range, Tensor? hidden)
        {
            using var weights = new ModelWeights(new SafeTensorArchive(directory), default);
            var stage = new StageContext(work, directory, weights, new PipelineParameters(spec, []), new(), default);
            var model = new EncoderModel(stage, config);
            var current = hidden ?? model.Embed(window);
            for (int layer = 0; layer < config.Layers; layer++)
                if (layer + 1 >= range.Start && layer + 1 < range.Start + range.Count)
                    current = model.Encode(current, layer, null);
            return current;
        }
    }
}
