using System.Collections.Concurrent;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.TestHost;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Observe each directed SignalR grant before the normal JSON transport serializes it.
/// No payload, authorization material or model data is retained.</summary>
internal sealed class ComputeGrants
{
    private readonly record struct Grant(Guid TaskId, Guid Job, bool Personal, bool Compiler, KernelProfileDto? Profile);
    private readonly ConcurrentDictionary<Guid, Grant> _observed = new();

    private void Observe(ExecutionRequestedDto grant)
    {
        ComputeLeaseProbe.Verify(grant);
        var spec = grant.Subtask.ExecutionSpec!;
        if (spec.KernelProfile?.CpuOnly == true && (spec.CompilerRequiresAccelerator ||
            grant.Subtask.ResourceRequirements is not { RequiresGpu: false, RequiresNpu: false, VideoMemoryBytes: 0 }))
            throw new InvalidDataException("A CPU-only graph was granted to an accelerator.");
        if (!_observed.TryAdd(grant.LeaseId, new(grant.Subtask.TaskId, grant.Subtask.Id,
                grant.Personal, spec.RunMode == "compile", spec.KernelProfile)))
            throw new InvalidDataException("A test lease was routed twice.");
    }

    internal void VerifyProfile(Guid task, KernelProfileDto profile, SubtaskDto[] jobs)
    {
        var grants = _observed.Values.Where(g => g.TaskId == task).ToArray();
        if (grants.Length != jobs.Length || !grants.Select(g => g.Job).ToHashSet().SetEquals(jobs.Select(j => j.Id)) ||
            !grants.Any(g => g.Compiler) || !grants.Any(g => !g.Compiler) ||
            grants.Any(g => g.Profile != profile) || jobs.Any(j => j.ExecutionSpec?.KernelProfile != profile))
            throw new InvalidDataException("A compile or execution grant lost the submitted kernel profile.");
        Console.WriteLine($"Verified kernel profile, operators={profile.Operators}, types={profile.Types}, grants={grants.Length}.");
    }

    internal void Verify(int submitted, bool personal, bool mixed, bool computeOnly)
    {
        var entries = _observed.Values.ToArray();
        int owner = entries.Count(e => e.Personal);
        if (entries.Length == 0 || submitted != entries.Length ||
            !mixed && owner != (personal ? entries.Length : 0))
            throw new InvalidDataException("Incomplete verification of compute grants.");
        Console.WriteLine($"Verified native grants, total={entries.Length}, personal={owner}, " +
            $"compiler={entries.Count(e => e.Compiler)}, dataOnly=True, captureAbsent={computeOnly}.");
    }

    internal sealed class Transport(ILogger<DefaultHubLifetimeManager<TaskHub>> logger, ComputeGrants probe)
        : DefaultHubLifetimeManager<TaskHub>(logger)
    {
        public override Task SendConnectionAsync(string connectionId, string methodName, object?[] args,
            CancellationToken cancellationToken = default)
        {
            if (methodName == nameof(ITaskHubClient.OnExecutionRequested))
            {
                if (args is not [ExecutionRequestedDto grant]) throw new InvalidDataException("Unexpected grant shape.");
                probe.Observe(grant);
            }
            return base.SendConnectionAsync(connectionId, methodName, args, cancellationToken);
        }
    }
}
