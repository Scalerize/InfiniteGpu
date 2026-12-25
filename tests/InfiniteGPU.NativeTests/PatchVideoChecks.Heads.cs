using System.Diagnostics;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class PatchVideoChecks
{
    // Measure both schedules on the same real, already-projected group. The timed
    // section excludes disk reads, projections, rotary coordinates and validation.
    private static void CompareHeadBatches(string root, int index, int threads, int pairs, CancellationToken ct)
    {
        if (index < 1 || threads < 1 || pairs < 1) throw new ArgumentOutOfRangeException();
        string work = Path.Combine(root, $"stage-{index}-0");
        string model = Path.Combine(root, $"weights-stage-{index}");
        var request = ReadRequest(work);
        var config = Configuration.Read<VisionConfiguration>(model);
        var clip = config.PatchVideo ?? throw new InvalidDataException("Missing patch geometry.");
        set_num_threads(threads);
        using var inference = no_grad();
        using var scope = NewDisposeScope();
        using var source = new ModelWeights(new SafeTensorArchive(model), ct);
        var stage = new StageContext(work, model, source, request.Parameters, request.Parameters.Pipeline.Limits!, ct);
        if (clip.Grid == null || stage.Start < 1 || stage.Start > clip.Layers)
            throw new InvalidDataException("Select a stage starting within a rotary attention stack.");
        var group = HeadGroupPlan.Select(clip.Tokens, clip.Width, clip.Heads, stage.Limits.PrefillChunkTokens);
        int batch = HeadMajorAttention.BatchHeads(group.Count, clip.Tokens, group.QueryRows);
        if (group.Count <= 1 || batch == 0) throw new InvalidDataException("No independent head groups.");
        string path = $"{clip.Root}layer.{stage.Start - 1}.";
        using var weights = source.Section(path);
        using var input = new ActivationStream(stage, false);
        var rows = input.ReadBounded(ActivationLimit.Floats(3, clip.Tokens, clip.Width), ActivationLimit.Integers());
        input.ExpectEnd();
        var hidden = weights.Norm(rows[0], path + "norm1", config.LayerNormEps);
        rows[0].Dispose();
        var positions = new VideoPositionTable(clip);
        var keys = Project("key");
        var values = Project("value");
        var queries = Project("query");
        hidden.Dispose();
        var reference = queries.clone();
        var alternate = queries.clone();
        var originalTimes = new double[pairs];
        var groupedTimes = new double[pairs];
        Console.WriteLine($"Layer {stage.Start - 1}, {clip.Tokens} rows, {clip.Width} channels, CPU threads {threads}, " +
            $"{group.Count} heads x {group.QueryRows} vs {batch} x {group.Count * group.QueryRows / batch}.");
        var errors = new ActivationError();
        for (int i = -1; i < pairs; i++)
        {
            double before, after;
            if (i % 2 == 0)
            {
                before = Timed(reference, group.Count);
                after = Timed(alternate, batch);
            }
            else
            {
                after = Timed(alternate, batch);
                before = Timed(reference, group.Count);
            }
            errors.Add(reference, alternate);
            Console.WriteLine($"{(i < 0 ? "warm-up" : "pair " + i)} {before:F3}s vs {after:F3}s.");
            if (i < 0) continue;
            originalTimes[i] = before;
            groupedTimes[i] = after;
        }
        errors.Verify(1e-5f);
        Console.WriteLine($"PASS median {Median(originalTimes):F3}s vs {Median(groupedTimes):F3}s.");

        Tensor Project(string role)
        {
            using var batchScope = NewDisposeScope();
            int columns = checked(group.Count * (clip.Width / clip.Heads));
            var x = weights.ProjectRows(hidden, path + "attention." + role, 0, columns);
            if (role != "value") positions.Apply(x, group.QueryRows, ct, group.Count);
            return (role == "query" ? x : HeadMajorAttention.Split(x, group.Count).contiguous()).MoveToOuterDisposeScope();
        }

        double Timed(Tensor destination, int heads)
        {
            destination.copy_(queries);
            long start = Stopwatch.GetTimestamp();
            HeadMajorAttention.Apply(destination, keys, values, clip.Tokens, group.QueryRows, heads, ct);
            return Stopwatch.GetElapsedTime(start).TotalSeconds;
        }

        static double Median(double[] values)
        {
            Array.Sort(values);
            return (values[values.Length / 2] + values[(values.Length - 1) / 2]) * .5;
        }
    }
}
