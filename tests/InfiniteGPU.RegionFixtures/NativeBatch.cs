namespace InfiniteGPU.TestHost;

/// <summary>Reuse the verified runtime image, with one disposable worker per fixture.
/// Only names from the compiled test suite can be selected for a replay.</summary>
public static class NativeBatch
{
    public static async Task<int> ExecuteAsync((bool Selected, string Fixture, int Calls)[] fixtures,
        bool all, string? names, Func<string, int, Task<int>> start, TextWriter output, CancellationToken token)
    {
        if (names != null && !all) throw new ArgumentException("Expected a complete suite for selection.", nameof(all));
        var selection = names?.Split(',');
        if (selection is { Length: > 0 } && (selection.Any(string.IsNullOrWhiteSpace) ||
            selection.Distinct(StringComparer.Ordinal).Count() != selection.Length))
            throw new InvalidDataException("A native fixture list must contain distinct names.");
        var requested = selection?.ToHashSet(StringComparer.Ordinal);
        var plan = fixtures.Where(item => (all || item.Selected) &&
            (requested == null || requested.Contains(item.Fixture))).ToArray();
        if (plan.Length == 0 || plan.Any(item => string.IsNullOrWhiteSpace(item.Fixture) || item.Calls <= 0) ||
            plan.Select(item => item.Fixture).Distinct(StringComparer.Ordinal).Count() != plan.Length ||
            requested != null && requested.Count != plan.Length)
            throw new InvalidDataException("The selected numerical check has a missing or duplicate fixture.");

        var failures = new List<string>();
        int result = 0;
        foreach (var item in plan)
        {
            token.ThrowIfCancellationRequested();
            int status;
            try
            {
                status = await start(item.Fixture, item.Calls);
            }
            catch (Exception ex) when (SignatureEvidence.MayContinue(ex))
            {
                token.ThrowIfCancellationRequested();
                output.WriteLine($"Worker error in {item.Fixture} ({ex.GetType().Name})");
                status = 1;
            }
            token.ThrowIfCancellationRequested();
            if (status == 0)
            {
                output.WriteLine($"VERIFIED {item.Fixture} ({item.Calls} calls)");
                continue;
            }

            failures.Add(item.Fixture);
            output.WriteLine($"FAIL {item.Fixture} exited with code {status}");
            if (result == 0) result = status;
        }
        output.WriteLine($"Native checks passed {plan.Length - failures.Count}/{plan.Length}.");
        if (failures.Count != 0) output.WriteLine($"Retry --oracles={string.Join(",", failures)}");
        return result;
    }
}
