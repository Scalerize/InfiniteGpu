using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Node;

/// <summary>Drain a matrix on terminal release before the next sequence can produce its artifact.</summary>
internal static class CodebookGeneration
{
    internal static async Task<GenerationUsage> RunAsync(DecoderPipeline pipeline, ClusterJob job, int[][] prompts,
        Func<int, int, FileStream> openCodes, ProviderConnection storage, IMessageChannel control,
        Func<ClusterProgress, bool, Task> progress, CancellationToken ct)
    {
        var head = job.Model.Config.Hybrid?.Feedback ?? throw new InvalidDataException("Missing feedback metadata.");
        var generated = new int[prompts.Length];
        var finish = new string[prompts.Length];
        var end = new int?[prompts.Length];
        int total = checked(prompts.Length * job.MaxNewTokens), completed = 0, row = 0;
        await foreach (var item in pipeline.GenerateBatchAsync(prompts, job.MaxNewTokens, ct, stopAtContext: true))
        {
            if (item.Sequence != row || item.Position != generated[row])
                throw new InvalidDataException("Unordered codebook batch.");
            generated[row]++;
            if (item.Final)
            {
                bool stopped = item.Token.Id == head.Codes.Eos;
                if (stopped) end[row] = head.Codes.Eos;
                finish[row] = stopped ? "stop" : "length";
                int frames = generated[row] - (stopped ? 1 : 0);
                await using var file = openCodes(row, frames);
                await storage.UploadCodesAsync(control, file, row, frames, ct);
                row++;
            }
            completed += item.Final ? job.MaxNewTokens - item.Position : 1;
            await progress(new("inference", completed, total, pipeline.Version), item.Final);
        }
        if (row != prompts.Length || completed != total) throw new InvalidDataException("Incomplete codebook batch.");
        return new(prompts.Sum(x => x.Length), generated, finish, Array.ConvertAll(prompts, x => x.Length), end);
    }
}
