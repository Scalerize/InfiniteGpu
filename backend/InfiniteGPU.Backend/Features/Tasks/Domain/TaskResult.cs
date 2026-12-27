using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Tasks.Domain;

internal enum ResultKind { File, Inline, Numpy, Adapter }
internal sealed record ResultSource(ArtifactAddress Address, string? Sha256, long? Bytes = null);
internal sealed record TaskResult(string Name, string Format, ResultKind Kind, ResultSource[] Sources,
    string? Payload = null, PinnedTokenDecoder? TextDecoder = null);
internal sealed record ResultItem(int Index, int Count, bool Microbatch, bool Adapter, TaskResult[] Files);

/// <summary>One outcome per requested output, in input order. Attempts and graph pages are not results.</summary>
internal static class TaskResults
{
    internal static TaskResult[] Build(IReadOnlyList<ResultItem> items)
    {
        if (items.Count == 0) return [];
        var first = items[0];
        if (first.Adapter && first.Count > 1)
            return [new("adapter", "safetensors", ResultKind.Adapter, [])];
        if (!first.Microbatch || first.Count == 1)
            return items.Count == 1 ? first.Files : items.SelectMany(item =>
                item.Files.Select(file => ForInput(file, item.Index))).ToArray();

        // Worker ordering, a retry, or different output orders must not swap tensors or samples.
        if (first.Count != items.Count) throw new InvalidDataException("Incomplete output batch.");
        var tensors = new Dictionary<string, TaskResult[]>(StringComparer.Ordinal);
        foreach (var file in first.Files)
            if (!tensors.TryAdd(file.Name, new TaskResult[items.Count]))
                throw new InvalidDataException("Duplicate output name.");
        for (int i = 0; i < items.Count; ++i)
        {
            var item = items[i];
            if (!item.Microbatch || item.Index != i || item.Count != items.Count || item.Files.Length != tensors.Count)
                throw new InvalidDataException("Missing or repeated output batch.");
            foreach (var file in item.Files)
            {
                if (!tensors.TryGetValue(file.Name, out var parts) || parts[i] != null)
                    throw new InvalidDataException("Invalid output batch.");
                parts[i] = file;
            }
        }

        var results = new List<TaskResult>();
        foreach (var (name, parts) in tensors)
        {
            if (parts.Any(part => part.Format != parts[0].Format))
                throw new InvalidDataException("Mismatched output formats.");
            if (parts[0].Format == "npy")
            {
                var files = new ResultSource[parts.Length];
                for (int i = 0; i < parts.Length; ++i)
                {
                    if (parts[i].Format != "npy" || parts[i].Sources is not [var file] ||
                        !TrainingShardPlanner.IsDigest(file.Sha256))
                        throw new InvalidDataException("Invalid NumPy output.");
                    files[i] = file;
                }
                results.Add(new(name, "npy", ResultKind.Numpy, files));
            }
            else
            {
                // A batch can also contain independent files such as an image for each input.
                results.AddRange(parts.Select(ForInput));
            }
        }
        return results.ToArray();
    }

    private static TaskResult ForInput(TaskResult file, int index) =>
        file with { Name = FormattableString.Invariant($"item-{index + 1}-{file.Name}") };
}
