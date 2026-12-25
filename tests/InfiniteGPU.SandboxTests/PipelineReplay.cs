using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

/// <summary>Replay a native export in successive isolated workers. A stored input is admitted
/// only if its digest matches the previous stage's reference output in the same branch.</summary>
internal static class PipelineReplay
{
    private sealed record Request(int Threads, Lease Parameters);
    private sealed record Lease(JsonElement Pipeline, Partition Partition);
    private sealed record Partition(Stage[] Stages, int Index, Window? Window);
    private sealed record Stage(int First, int Count, long MemoryBytes, long DownloadBytes, long MatrixWorkspaceBytes, long StreamFromBytes);
    private sealed record Window(int Index, int Count);

    internal static async Task RunAsync(string directory, string[] options)
    {
        int first = 0, take = int.MaxValue;
        TimeSpan? timeout = null;
        for (int i = 0; i < options.Length; i += 2)
        {
            if (i + 1 == options.Length || !int.TryParse(options[i + 1], NumberStyles.None,
                CultureInfo.InvariantCulture, out int value)) throw new ArgumentException("Expected an integer.");
            switch (options[i])
            {
                case "--from": first = value; break;
                case "--take" when value > 0: take = value; break;
                case "--timeout" when value > 0: timeout = TimeSpan.FromSeconds(value); break;
                default: throw new ArgumentException("Expected --from, --take or --timeout in seconds.");
            }
        }
        var initial = Read(0, 0);
        var plan = initial.Parameters.Partition?.Stages ?? throw new InvalidDataException("A partition plan is required.");
        if (first >= plan.Length) throw new ArgumentOutOfRangeException(nameof(first));
        int end = first + Math.Min(take, plan.Length - first);
        int next = 0, workers = 0;
        long peak = 0, traffic = 0;
        double compute = 0, elapsed = 0;
        string[] previous = [];
        for (int i = 0; i < end; i++)
        {
            var stage = plan[i];
            if (stage.First != next || stage.Count < 1 || stage.MemoryBytes < 1)
                throw new InvalidDataException("The block ranges must be contiguous and have a memory budget.");
            next = checked(next + stage.Count);
            bool last = i + 1 == plan.Length;
            int jobs = i == 0 || last ? 1 : previous.Length;
            var outputs = new List<string>();
            for (int branch = 0; branch < jobs; ++branch)
            {
                string folder = StageDirectory(i, branch);
                var request = Read(i, branch);
                var current = request.Parameters.Partition;
                if (current.Index != i || request.Threads != initial.Threads || !current.Stages.SequenceEqual(plan) ||
                    !JsonElement.DeepEquals(request.Parameters.Pipeline, initial.Parameters.Pipeline) ||
                    jobs > 1 && current.Window != new Window(branch, jobs))
                    throw new InvalidDataException("A request changes the model, stage plan or branch order.");
                if (i >= first)
                {
                    if (last && previous.Length > 1)
                    {
                        for (int j = 0; j < previous.Length; ++j)
                            traffic += Compare(previous[j], Path.Combine(folder, $"input.{j}.activation"));
                    }
                    else if (i > 0) traffic += Compare(previous[branch], Path.Combine(folder, "input.activation"));
                    string weights = Path.Combine(directory, $"weights-stage-{i}");
                    long limit = 1 + (stage.MemoryBytes - 1) / 1048576;
                    Console.WriteLine($"Stage {i} [{stage.First},{next}) branch {branch + 1}/{jobs}, {limit} MiB.");
                    var result = await PipelineStageCheck.RunAsync(weights, folder, limit, timeout);
                    peak = Math.Max(peak, result.PeakBytes);
                    compute += result.ComputeSeconds;
                    elapsed += result.TotalSeconds;
                    ++workers;
                }
                if (last) continue;
                int files = Directory.GetFiles(folder, "expected.*.activation").Length;
                if (files == 0) outputs.Add(Path.Combine(folder, "expected.activation"));
                else
                {
                    if (i != 0) throw new InvalidDataException("Unexpected secondary window split.");
                    for (int j = 0; j < files; ++j) outputs.Add(Path.Combine(folder, $"expected.{j}.activation"));
                }
            }
            previous = outputs.ToArray();
        }
        Console.WriteLine($"PASS {workers} serial AppContainers for stages [{first},{end}), {traffic} verified input bytes, " +
            $"compute {compute:F3}s, total {elapsed:F3}s, peak commit {peak / 1048576d:F1} MiB.");

        string StageDirectory(int index, int branch) => Path.Combine(directory, $"stage-{index}-{branch}");
        Request Read(int index, int branch)
        {
            string file = Path.Combine(StageDirectory(index, branch), "request.json");
            return JsonSerializer.Deserialize<Request>(File.ReadAllBytes(file), JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Missing pipeline request.");
        }
    }

    private static long Compare(string source, string input)
    {
        using var expected = File.OpenRead(source);
        using var actual = File.OpenRead(input);
        if (actual.Length != expected.Length || !SHA256.HashData(expected).AsSpan().SequenceEqual(SHA256.HashData(actual)))
            throw new InvalidDataException("An isolated input differs from its upstream activation.");
        return actual.Length;
    }
}
