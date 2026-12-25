using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    // A stack stored as a single tensor can still be assigned by leading-axis range.
    // The virtual rows retain their original file, offsets and storage representation.
    internal WeightSlice[] StageIndex(WeightSlice[] input)
    {
        if (ImageLayout is { } layout) return ImageWeights.Canonical(layout, input);
        return PatchDetection?.Positions == null ? input : PatchDetection.SplitPositions(input);
    }
}

public sealed partial record PatchDetectionGeometry
{
    public string LayerPositions(int index) => FormattableString.Invariant($"{Root}encoder.layer.{index}.mid_position_embeddings");

    internal WeightSlice[] SplitPositions(WeightSlice[] input)
    {
        int position = Array.FindIndex(input, t => t.Name == Positions);
        if (position < 0) return input;
        var source = input[position];
        int depth = Layers - 1;
        if (depth < 1 || source.SourceLayout != null ||
            !source.Dimensions.AsSpan().SequenceEqual([(long)depth, 1, InitialTokens, Width]) ||
            source.Length <= 0 || source.Length % depth != 0)
            throw new InvalidDataException("Invalid intermediate patch positions.");
        var result = new WeightSlice[checked(input.Length - 1 + depth)];
        input.AsSpan(0, position).CopyTo(result);
        var names = input.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        long bytes = source.Length / depth;
        for (int i = 0; i < depth; ++i)
        {
            string key = LayerPositions(i);
            if (!names.Add(key)) throw new InvalidDataException("Duplicate layer positions.");
            long offset = checked(source.Offset + i * bytes);
            result[position + i] = source with
            {
                Name = key,
                Dimensions = [1, InitialTokens, Width],
                Offset = offset,
                Length = bytes,
                PreviousPayloadEnd = i == 0 ? source.PreviousPayloadEnd : offset
            };
        }
        input.AsSpan(position + 1).CopyTo(result.AsSpan(position + depth));
        return result;
    }
}
