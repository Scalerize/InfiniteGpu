using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class DetectionLayout
{
    internal static TensorSpec Resolve(TensorSpec boxes, TensorSpec scores)
    {
        if (boxes.Type != ScalarType.Float32 || scores.Type != ScalarType.Float32 ||
            boxes.Dimensions.AsSpan() is not [long batch, long count, 4] ||
            scores.Dimensions.AsSpan() is not [long rows, long classes, long width] ||
            rows != batch || count != width) throw new InvalidDataException("Invalid detection input layout.");
        return new(ScalarType.Int64, [batch * classes, 3]);
    }

    // Only the current region's score input is inspected. No activation is read or retained
    // during calibration or plan construction, and no maximum is cached across invocations.
    internal static void Validate(TopDetection op, TensorSpec scores, int slot, IRegionInputs inputs,
        CancellationToken token)
    {
        if (slot >= inputs.Count || inputs[slot].Length != scores.Bytes)
            throw new InvalidDataException("Incorrect detection score buffer.");
        var data = MemoryMarshal.Cast<byte, float>(inputs[slot]);
        int count = (int)scores.Dimensions[2];
        for (int row = 0; row < data.Length; row += count)
        {
            float best = float.NegativeInfinity;
            bool ambiguous = false;
            for (int i = row; i < row + count; ++i)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                float score = data[i];
                if (!float.IsFinite(score) || float.IsSubnormal(score))
                    throw new NotSupportedException("Detection scores must be finite and stable across devices.");
                if (score > best) { best = score; ambiguous = false; }
                else if (score == best) ambiguous = true;
            }
            if (ambiguous || op.ScoreThreshold is float threshold && best <= threshold)
                throw new NotSupportedException("This input needs variable-size detection or tie handling.");
        }
    }
}
