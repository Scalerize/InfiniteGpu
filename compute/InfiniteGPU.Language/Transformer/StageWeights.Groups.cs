using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal sealed partial class StageWeights
{
    private readonly record struct ProjectionNames(string First, string Second, string? Third);
    private sealed record ProjectionGroup(StackedProjectionRows Rows, FrozenMatrix[] Parts, FusionPolicy Policy);
    private readonly Dictionary<ProjectionNames, ProjectionGroup?> _groups = [];
    private readonly Dictionary<(int Width, int A, int B, int C), FusionPolicy> _choices = [];

    (Tensor, Tensor) IGatedWeights.Pair(Tensor input, string first, string second, CancellationToken ct)
    {
        if (ProjectGroup(input, first, second, null, ct) is { } pair) return (pair[0], pair[1]);
        var weights = (IGatedWeights)this;
        return (weights.Project(input, first, ct), weights.Project(input, second, ct));
    }

    (Tensor, Tensor, Tensor) IGatedWeights.Triple(Tensor input, string first, string second, string third, CancellationToken ct)
    {
        if (ProjectGroup(input, first, second, third, ct) is { } triple) return (triple[0], triple[1], triple[2]);
        var weights = (IGatedWeights)this;
        return (weights.Project(input, first, ct), weights.Project(input, second, ct), weights.Project(input, third, ct));
    }

    internal Tensor[]? ProjectGroup(Tensor input, string first, string second, string? third, CancellationToken ct)
    {
        if (_readers.Count == 0) return null;
        var key = new ProjectionNames(first, second, third);
        if (!_groups.TryGetValue(key, out var group)) _groups.Add(key, group = FindGroup(key));
        if (group == null || !group.Rows.Eligible(input)) return null;
        var trial = group.Policy.Begin(input.size(0), group.Parts.Length, input.requires_grad && is_grad_enabled(),
            mode: ProjectionMode.Tiled);
        Tensor[] outputs;
        if (trial.Fused)
        {
            var projection = new FrozenMatrix(group.Rows, false, Gradient);
            var result = projection.Project(input, null, ct, null, null, trial.Timing);
            outputs = result.split(group.Rows.Sections, 1);
        }
        else
        {
            outputs = new Tensor[group.Parts.Length];
            for (int i = 0; i < outputs.Length; ++i)
                outputs[i] = group.Parts[i].Project(input, null, ct, null, null, trial.Timing);
        }
        trial.End();
        return outputs;
    }

    private ProjectionGroup? FindGroup(ProjectionNames key)
    {
        IMatrixRows? Reader(string name) =>
            _values.ContainsKey(name + ".bias") ? null : _readers.GetValueOrDefault(name + ".weight");

        var a = Reader(key.First);
        var b = Reader(key.Second);
        var c = key.Third == null ? null : Reader(key.Third);
        if (a == null || b == null || key.Third != null && c == null ||
            StackedProjectionRows.Local(a, b, c) is not { } rows) return null;
        var policy = GroupPolicy(rows.Columns, a.Rows, b.Rows, c?.Rows ?? 0);
        FrozenMatrix Part(IMatrixRows reader) => new(reader, false, Gradient);
        return new(rows, c == null ? [Part(a), Part(b)] : [Part(a), Part(b), Part(c)], policy);
    }

    internal FusionPolicy GroupPolicy(int width, int first, int second, int third = 0)
    {
        var shape = (width, first, second, third);
        if (!_choices.TryGetValue(shape, out var policy)) _choices.Add(shape, policy = new());
        return policy;
    }

    internal void DiscardPending()
    {
        foreach (var choice in _choices.Values) choice.DiscardPending();
    }
}
