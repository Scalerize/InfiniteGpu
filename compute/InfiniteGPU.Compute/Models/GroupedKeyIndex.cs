using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>One key summarizes a complete group. The open tail is always causal and
/// does not consume any of the budget for complete groups.</summary>
public sealed record GroupedKeyIndex(int Heads, int Channels, int GroupSize, int Budget)
{
    [System.Text.Json.Serialization.JsonIgnore] public int SelectedGroups => Budget / GroupSize;
    public bool RequiresSelection(int tokens) => tokens / GroupSize > SelectedGroups;

    // At most k complete groups and an unfinished tail require no selection.
    // The following token closes group k+1 and starts the first ranked row.
    internal long UnrankedRows => (SelectedGroups + 1L) * GroupSize - 1;
    public long SelectionCount(int position, int rows) =>
        Math.Clamp((long)position + rows - UnrankedRows, 0, rows) * SelectedGroups;

    public void ValidateSelection(int position, int rows, int[]? received)
    {
        long expected = SelectionCount(position, rows);
        if (expected == 0 && received == null) return;
        if (expected == 0 || received?.Length != expected)
            throw new InvalidDataException("Missing or unexpected attention selections.");
        int first = rows - received.Length / SelectedGroups;
        for (int row = first; row < rows; ++row)
        {
            long completed = ((long)position + row + 1) / GroupSize;
            int previous = -1;
            foreach (int id in received.AsSpan((row - first) * SelectedGroups, SelectedGroups))
            {
                if (id <= previous || id >= completed)
                    throw new InvalidDataException("Attention selections must be ordered, unique and causal.");
                previous = id;
            }
        }
    }

    internal long HistoryBytes(TransformerShape model, Workload job) =>
        checked((long)(job.ContextTokens / GroupSize) * Channels * sizeof(float) +
            (GroupSize - 1L) * (Channels + (long)model.RotaryChannels) * job.WeightBytes);

    internal long Workspace(TransformerShape model, Workload job, bool follower = false)
    {
        int context = job.TrainingOnly ? job.ChunkTokens : job.ContextTokens;
        if (!RequiresSelection(context)) return 0;
        checked
        {
            long tokens = job.ChunkTokens;
            long groups = context / GroupSize;
            // Keep this in sync with KeySelection. One row is always computable,
            // even if its score tile alone exceeds the normal scratch budget.
            long row = groups * (Heads + 1L) * sizeof(float);
            long tile = Math.Clamp(PipelinePlanner.MaximumPrefixMaskBytes / row, 1, tokens);
            long rank = tile * row + (tokens + 1) * SelectedGroups * sizeof(int);
            long projected = tokens * (4L * (Heads + 1L) * Channels + model.RotaryChannels) * sizeof(float);
            // Page buffers are budgeted by AttentionLayout. Unpaged sparse queries
            // gather just the selected K/V rows and the unfinished tail.
            long gather = job.TrainingOnly || job.AttentionPageTokens != 0 ? 0 :
                ((long)SelectedGroups * GroupSize + GroupSize - 1) *
                (2L * model.KeyValueWidth * job.WeightBytes + 2L * sizeof(long));
            long choices = tokens * SelectedGroups * sizeof(int);
            // Followers decode the selected groups and retain a copy for shared layers.
            if (follower) return gather + choices * (2L + job.EvaluationSlots);
            return projected + Math.Max(rank, gather + choices);
        }
    }

    internal static GroupedKeyIndex? Read(JsonElement text, string pattern)
    {
        if (!pattern.Contains('i')) return null;
        int ReadNumber(string key) => text.TryGetProperty(key, out var item) && item.TryGetInt32(out int n)
            ? n : throw new InvalidDataException(TensorProgram.Incomplete);
        if (ReadNumber("indexer_kv_heads") != 1)
            throw new NotSupportedException("The grouped attention index needs one shared key.");
        return new(ReadNumber("indexer_n_heads"), ReadNumber("indexer_head_dim"),
            ReadNumber("indexer_compress_ratio"), ReadNumber("indexer_budget"));
    }

    internal void Validate(TransformerShape model)
    {
        if (Heads < 1 || Channels < model.RotaryChannels || GroupSize < 1 || Budget < GroupSize ||
            model.SlidingWindow != 0 || !model.QueryKeyNorm)
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = checked((Heads + 1) * Channels);
    }
}
