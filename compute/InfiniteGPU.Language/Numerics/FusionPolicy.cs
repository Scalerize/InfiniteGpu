namespace InfiniteGPU.Language.Numerics;

internal enum ProjectionMode { Resident, Tiled }

/// <summary>One policy per group geometry. A stage can retain some layers and stream
/// others. The cost of decoding tiles must not influence the resident BLAS decision.</summary>
internal sealed class FusionPolicy
{
    private readonly Dictionary<(long Rows, ProjectionMode Mode), KernelChoice> _profiles = [];
    private readonly Dictionary<(long Rows, ProjectionMode Mode), TrainingFusion> _training = [];

    internal KernelChoice ForRows(long rows, ProjectionMode mode = ProjectionMode.Resident)
    {
        var key = (rows, mode);
        if (!_profiles.TryGetValue(key, out var trial)) _profiles.Add(key, trial = new());
        return trial;
    }

    internal TrainingFusion ForGradient(long rows, ProjectionMode mode = ProjectionMode.Resident)
    {
        var key = (rows, mode);
        if (!_training.TryGetValue(key, out var trial)) _training.Add(key, trial = new());
        return trial;
    }

    internal ProjectionTrial Begin(long rows, int parts, bool gradient, bool measureDerivative = true,
        ProjectionMode mode = ProjectionMode.Resident)
    {
        if (gradient && measureDerivative) return ForGradient(rows, mode).Begin(parts);
        // On lightweight calls the cost of a managed backward callback can dominate the
        // whole projection. Time the native forward with its autograd graph intact.
        var choice = gradient ? ForGradient(rows, mode).Choice : ForRows(rows, mode);
        return new(choice.Begin(out long start), choice, start, null);
    }

    internal void DiscardPending()
    {
        foreach (var trial in _training.Values) trial.DiscardPending();
    }
}
