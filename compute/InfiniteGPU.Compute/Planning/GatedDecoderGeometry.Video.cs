using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record GatedDecoderGeometry
{
    [JsonIgnore] public bool SupportsVideo => VisionConfig != null && VideoTokenId != ImageTokenId &&
        (uint)VideoTokenId < (uint)TextConfig.VocabSize;

    /// <summary>A frame group is consumed as one temporal patch. A short last group repeats its final sample.</summary>
    public int VideoGroups(int frames)
    {
        if (!SupportsVideo || frames < 1) throw new InvalidDataException("Invalid temporal patch layout.");
        var vision = VisionConfig!;
        return 1 + (Math.Min(frames, vision.MaxFrames ?? frames) - 1) / vision.PatchTemporal;
    }

    // One timestamp uses at most ten decimal digits for seconds and a tenth,
    // a separating token and the text "Time: " plus suffix. Include two outer markers.
    public int VideoTokens(int frames, int inputGridRows = 0) => (int)Math.Min(TextConfig.MaxPositionEmbeddings,
        checked(2L + (long)VideoGroups(frames) * (VisionConfig!.OutputRows(inputGridRows) + 20L)));

    /// <summary>A stage retains its input decoder during video processing and its
    /// projection accumulator during a local handoff. Charge these only on the PCs
    /// owning the corresponding blocks, in addition to the largest layer workspace.</summary>
    public PipelineLayout RetainMedia(PipelineLayout layout, int inputGridRows, int frames, int sourcePixels, long codecBytes)
    {
        if (VisionConfig is not { } tower || frames == 0 && inputGridRows == 0) return layout;
        checked
        {
            long rows = inputGridRows > 0 ? inputGridRows : tower.Patches;
            long pixels = rows * tower.Channels * sizeof(float);
            long input = pixels / tower.PatchTemporal;
            if (frames > 0) input += codecBytes + 8L * sourcePixels + pixels;
            long groups = frames > 0 ? VideoGroups(frames) : 1;
            long output = Math.Min(TextConfig.MaxPositionEmbeddings, groups * tower.OutputRows(inputGridRows));
            var blocks = layout.Blocks.ToArray();
            blocks[0] += new BlockFootprint(input, 0);
            if (blocks.Length > Embedding)
                blocks[Embedding] += new BlockFootprint(output * TextConfig.HiddenSize * sizeof(float), 0);
            return layout with { Blocks = blocks };
        }
    }

    public long TransferBytes(int block, int sequence, int videoFrames, int inputGridRows = 0)
    {
        checked
        {
            long rows = sequence;
            if (VisionConfig is { } vision)
            {
                long output = vision.OutputRows(inputGridRows);
                long groups = videoFrames > 0 ? VideoGroups(videoFrames) : 1;
                if (block < Embedding)
                {
                    bool projected = block == Embedding - 1;
                    long values = projected ? output * TextConfig.HiddenSize :
                        (long)(inputGridRows == 0 ? vision.Patches : inputGridRows) * vision.HiddenSize;
                    // One FP32 matrix. An adaptive grid carries its five-integer (H,W,index,count,time) grid.
                    return 9L + groups * (20L + (videoFrames > 0 || inputGridRows > 0 ? 32L : 0) + values * sizeof(float));
                }
                rows += videoFrames > 0 ? VideoTokens(videoFrames, inputGridRows) : output + 2L;
            }
            return 29L + Math.Min(rows, TextConfig.MaxPositionEmbeddings) * TextConfig.HiddenSize * sizeof(float);
        }
    }
}
