using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

/// <summary>Pass the worker's opaque frames through the same fan-out and ordered join as the server.</summary>
internal sealed class OfflineStageChain(PipelineJob job, Dictionary<string, JsonElement> inputs, PipelineStage[] stages,
    int windows, int threads, bool export, Func<string, string> directory, Action<string> prepare)
{
    internal int Branches { get; private set; } = 1;
    internal double Seconds { get; private set; }
    internal long ActivationBytes { get; private set; }
    internal int MaximumConcurrentBranches { get; init; } = int.MaxValue;
    private string[] _previous = [];

    internal PipelineReply Run(int index, string model, bool trace, CancellationToken ct,
        Func<string, string, PipelineParameters, PipelineReply>? syntheticInput = null, SafeTensorArchive? archive = null,
        Func<string, string, PipelineParameters, PipelineReply>? isolated = null)
    {
        bool first = index == 0, last = index == stages.Length - 1;
        int jobs = last ? 1 : Branches;
        var replies = new PipelineReply[jobs];
        var next = new string[jobs];
        var start = Stopwatch.GetTimestamp();
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(jobs, MaximumConcurrentBranches) };
        Parallel.For(0, jobs, options, branch =>
        {
            string work = directory($"stage-{index}-{branch}");
            PipelineActivation[]? join = null;
            if (first) prepare(work);
            else if (last && Branches > 1)
            {
                join = new PipelineActivation[Branches];
                for (int w = 0; w < Branches; ++w)
                {
                    join[w] = new("", "", new FileInfo(_previous[w]).Length);
                    File.Move(_previous[w], Path.Combine(work, $"input.{w}.activation"));
                }
            }
            else File.Move(_previous[branch], Path.Combine(work, "input.activation"));
            var partition = stages.Length == 1 ? null : new PipelinePartition(stages, index, MaxWindows: windows,
                Window: jobs > 1 ? new(0, 1, branch, jobs) : null, Join: join);
            var parameters = new PipelineParameters(job, inputs, partition)
                { StreamFromBytes = partition == null ? stages[index].StreamFromBytes : 0 };
            var executor = first && syntheticInput != null ? syntheticInput : isolated;
            var reply = executor != null ? executor(work, model, parameters) :
                PipelineRunner.RunModel(work, model, parameters, job.Limits!, threads, ct, archive);
            if (!reply.Ok) throw new InvalidDataException(reply.Error);
            if (export && (!first || syntheticInput == null)) OfflineStageReference.Save(work, new(threads, parameters), reply);
            replies[branch] = reply;
            next[branch] = Path.Combine(work, "result.bin");
        });
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        Seconds += elapsed;
        if (first && replies[0].Windows is > 1)
        {
            Branches = replies[0].Windows!.Value;
            string root = Path.GetDirectoryName(next[0])!;
            next = Enumerable.Range(0, Branches).Select(i => Path.Combine(root, $"result.{i}.bin")).ToArray();
        }
        _previous = next;
        long bytes = last ? 0 : next.Sum(path => new FileInfo(path).Length);
        ActivationBytes += bytes;
        if (trace) Console.WriteLine($"  stage {index} workers={jobs} time={elapsed:F3}s " +
            $"sum={replies.Sum(r => r.Seconds):F3}s activations={bytes}B");
        return replies[0];
    }
}
