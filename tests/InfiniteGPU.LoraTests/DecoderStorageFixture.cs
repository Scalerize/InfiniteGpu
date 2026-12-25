using System.Net;
using System.Runtime.Versioning;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Node;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.LoraTests;

/// <summary>Exercise the node's storage client over loopback without allocating an external account.</summary>
[SupportedOSPlatform("windows")]
internal static class DecoderStorageFixture
{
    internal static ComputeOptions Settings(Workload workload)
    {
        var options = LanguageBenchmark.Settings(1);
        options.MemoryCeilingMiB = 384;
        options.ContextTokens = workload.ContextTokens;
        options.PrefillChunkTokens = workload.ChunkTokens;
        options.Validate();
        return options;
    }

    internal static async Task<(DecoderPipeline Pipeline, DecoderSession[] Sessions)> OpenAsync(string directory,
        ComputeOptions options, StageDefinition[] stages, bool tokenizer, CancellationToken ct, bool planned = false)
    {
        var source = new SafeTensorArchive(directory);
        var sessions = new List<DecoderSession>();
        try
        {
            foreach (var stage in stages)
            {
                var limits = options;
                if (planned)
                {
                    limits = Settings(stage.Workload);
                    limits.MemoryCeilingMiB = checked((int)((stage.PeakBytes + 1048575) >> 20));
                    limits.Validate();
                }
                sessions.Add(await DecoderSession.StartAsync(limits, stage, source, ct,
                    stage.First && tokenizer ? directory : null));
            }
            if (sessions.Select(s => s.ProcessId).Distinct().Count() != stages.Length ||
                sessions.Skip(1).Any(s => s.Tokenizer != null))
                throw new InvalidDataException("Invalid decoder isolation.");
            return (new(sessions.Select(s => s.OwnedStage()).ToArray()), sessions.ToArray());
        }
        catch
        {
            foreach (var session in sessions) await session.DisposeAsync();
            throw;
        }
    }

    internal static WebApplication CreateServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        return builder.Build();
    }
}
