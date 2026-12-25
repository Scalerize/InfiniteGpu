using System.Globalization;

namespace InfiniteGPU.Compute.Models;

public sealed partial record FlowConfiguration
{
    /// <summary>Partition the input embedding, each joint attention layer and the final velocity head.
    /// Ignore the training alias of the selected EMA parameters and the classifier-free dropout vector.</summary>
    public int BlockOf(string name)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal)) return -1;
        var suffix = name.AsSpan(Prefix.Length);
        const string shared = "shared_blocks.";
        if (suffix.StartsWith(shared, StringComparison.Ordinal))
        {
            var rest = suffix[shared.Length..];
            int separator = rest.IndexOf('.');
            if (separator <= 0 || !int.TryParse(rest[..separator], NumberStyles.None, CultureInfo.InvariantCulture,
                    out int index) || (uint)index >= (uint)NumSharedBlocks)
                throw new InvalidDataException(TensorProgram.Incomplete);
            return index + 1;
        }
        if (suffix.StartsWith("modality_final_layers.0.", StringComparison.Ordinal)) return BlockCount - 1;
        if (suffix is "pos_mtx" or "cond_pos_mtx" || suffix.StartsWith("z_proj.", StringComparison.Ordinal) ||
            suffix.StartsWith("cond_embedder.y_proj.", StringComparison.Ordinal) ||
            TimeStartTokens > 0 && suffix.StartsWith("time_embedder_dict.time_start.", StringComparison.Ordinal) ||
            TimeEndTokens > 0 && suffix.StartsWith("time_embedder_dict.time_end.", StringComparison.Ordinal) ||
            TimeDeltaTokens > 0 && suffix.StartsWith("time_embedder_dict.time_delta.", StringComparison.Ordinal)) return 0;
        return -1;
    }

    /// <summary>IGPA header, one rank-three FP32 tensor and, until the velocity head, one Int64 seed.</summary>
    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)BlockCount) throw new ArgumentOutOfRangeException(nameof(block));
        const int frame = 9 + 4 + 8 + 3 * sizeof(int);
        checked
        {
            if (block == BlockCount - 1) return frame + (long)NumLatent * DimLatent * sizeof(float);
            int length = block == BlockCount - 2 ? Patches : Tokens;
            return frame + 8 + sizeof(long) + (long)length * HiddenSize * sizeof(float);
        }
    }

    // At small tile sizes keep only K and V for the whole sequence. Larger budgets use the
    // packed single projection. The scheduler and worker must select the same allocation.
    public bool QueryByTile(int rows) => rows < HiddenSize / NumHeads;

    // At very small budgets a full pair of key/value matrices dominates all other storage.
    // Keep an extra output buffer only when it costs less than the projections it replaces.
    public FlowAttentionLayout AttentionLayout(int prefillChunkTokens)
    {
        if (prefillChunkTokens < 1) throw new ArgumentOutOfRangeException(nameof(prefillChunkTokens));
        checked
        {
            long state = (long)Tokens * HiddenSize;
            int rows = Math.Min(prefillChunkTokens, Tokens);
            int headWidth = HiddenSize / NumHeads;
            long persistent = (QueryByTile(prefillChunkTokens) ? 3 : 4) * state;
            long scores = 2L * Math.Min(rows, headWidth) * Tokens * NumHeads;
            long perRow = Math.Max(10L * HiddenSize, 4L * HiddenSize + 3L * Expansion);
            long scratch = Math.Max(scores + 4L * rows * HiddenSize, rows * perRow);
            long full = persistent + scratch;
            // SDPA and the matrix projections run sequentially. The same bytes fit more
            // dense rows than score rows, avoiding repeated passes over streamed matrices.
            int dense = (int)Math.Min(Tokens, scratch / perRow);
            var ordinary = new FlowAttentionLayout(0, dense, Math.Min(rows, headWidth), full * sizeof(float));
            if (3L * rows >= NumHeads || !QueryByTile(prefillChunkTokens)) return ordinary;

            int group = rows;
            int width = group * headWidth;
            int batch = (int)Math.Min(Math.Min(Tokens, headWidth), (long)rows * NumHeads);
            long live = 2 * state + (3L * width + 2) * Tokens; // X, output, Q/K/V and two row norms
            // The score and projection buffers are never live together. Reuse the dense
            // budget to increase the query tile without increasing the peak.
            long rowCost = 2L * Tokens * group + 4L * width;
            int queries = (int)Math.Min(batch, Math.Max(rows, batch * perRow / rowCost));
            long grouped = live + Math.Max(queries * rowCost, batch * perRow);
            return grouped < full ? new(group, batch, queries, grouped * sizeof(float)) : ordinary;
        }
    }

    /// <summary>FP32 peak excluding process, checkpoint and optional matrix optimizations.</summary>
    public long WorkspaceBytes(int block, int prefillChunkTokens)
    {
        if ((uint)block >= (uint)BlockCount) throw new ArgumentOutOfRangeException(nameof(block));
        if (prefillChunkTokens < 1) throw new ArgumentOutOfRangeException(nameof(prefillChunkTokens));
        checked
        {
            long rows = Math.Min(prefillChunkTokens, Tokens);
            long state = (long)Tokens * HiddenSize;
            long latent = (long)NumLatent * DimLatent;
            if (block == 0)
                return (state + (long)ConditionTokens * DimCondition + 2 * latent + 12 * rows * HiddenSize) * sizeof(float);
            if (block == BlockCount - 1)
            {
                // A direct handoff may retain the entire shared sequence backing the patch view.
                long head = Math.Min(rows, Patches) * (4L * HiddenSize + (long)PatchSize * DimLatent);
                return (state + latent + head) * sizeof(float);
            }

            return AttentionLayout(prefillChunkTokens).Workspace;
        }
    }
}

public readonly record struct FlowAttentionLayout(int HeadsPerGroup, int ProjectionRows, int AttentionRows, long Workspace);
