namespace InfiniteGPU.Pipelines.Runtime;

internal readonly record struct Similarity(float Score);
internal readonly record struct ScoredLabel(string Label, float Score);
internal readonly record struct GeneratedAnswer(string Answer);
internal readonly record struct SelectedAnswer(string Answer, float Score);

internal static class Classification
{
    internal static PipelineReply Top(float[] scores, IReadOnlyDictionary<int, string>? labels, int count = 5) =>
        Rank(scores, i => labels?.GetValueOrDefault(i) ?? $"LABEL_{i}", count);

    internal static PipelineReply Rank(float[] scores, Func<int, string> label, int? count = null)
    {
        int take = Math.Min(scores.Length, count ?? scores.Length);
        // Keep equal scores in vocabulary order. Resolve names only for rows that survive selection.
        var order = Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).Take(take);
        return PipelineReply.Data(order.Select(i => new ScoredLabel(label(i), scores[i])).ToArray());
    }
}
