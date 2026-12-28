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
    internal readonly record struct TrainingGrant(Guid Lease, Guid Device, Guid TaskId, Guid Job, Guid Scope,
        string Phase, bool Personal);
    private readonly ConcurrentQueue<TrainingGrant> _training = new();
    private readonly ConcurrentQueue<(Guid Device, Guid Job, Guid? Source)> _inference = new();
    private int _regionReleases;
    internal int RegionReleases => Volatile.Read(ref _regionReleases);

    private void Observe(ExecutionRequestedDto grant)
    {
        ComputeLeaseProbe.Verify(grant);
        var spec = grant.Subtask.ExecutionSpec!;
        if (spec.RegionReuse is { } sources)
        {
            if (grant.Subtask.DeviceId is not Guid recipient || spec.RunMode != "inference" ||
                spec.TrainConfig != null || spec.TrainingRound != null || spec.CapturedSgd != null ||
                spec.SgdBatch != null || spec.OptimizerModelUrl != null || spec.CheckpointUrl != null ||
                spec.EvalModelUrl != null || spec.CheckpointShardUrls.Count != 0 ||
                !ArtifactReference.IsFor(spec.OnnxModelUrl, grant.Subtask.TaskId, sources.SourceSubtaskId,
                    TaskUploadFileType.Model, "model", "onnx"))
                throw new InvalidDataException("A region grant exceeded its authorized model and tensors.");
            _inference.Enqueue((recipient, grant.Subtask.TaskId, sources.PreviousOutputs?.TaskId));
        }
        if (spec.RegionPhase is "forward" or "backward")
        {
            if (grant.Subtask.ResourceRequirements is not { RequiresGpu: false, RequiresNpu: false, VideoMemoryBytes: 0 } ||
                grant.Subtask.DeviceId is not Guid device || spec.RegionReuse is not { } region)
                throw new InvalidDataException("A training region was granted to an unqualified accelerator.");
            _training.Enqueue(new(grant.LeaseId, device, grant.Subtask.TaskId, grant.Subtask.Id,
                region.Scope, spec.RegionPhase, grant.Personal));
        }
        if (spec.KernelProfile?.CpuOnly == true && (spec.CompilerRequiresAccelerator ||
            grant.Subtask.ResourceRequirements is not { RequiresGpu: false, RequiresNpu: false, VideoMemoryBytes: 0 }))
            throw new InvalidDataException("A CPU-only graph was granted to an accelerator.");
        if (!_observed.TryAdd(grant.LeaseId, new(grant.Subtask.TaskId, grant.Subtask.Id,
                grant.Personal, spec.RunMode == "compile", spec.KernelProfile)))
            throw new InvalidDataException("A test lease was routed twice.");
    }

    internal void VerifyWideRegions()
    {
        var training = _training.ToArray();
        if (training is not [{ Phase: "forward" }, { Phase: "forward" }, { Phase: "backward" }] ||
            training[0].Scope != training[1].Scope || training[1].Scope == training[2].Scope ||
            _inference.ToArray() is not [var producer, var consumer, var gradient] || producer.Source != null ||
            consumer.Source != producer.Job || gradient.Source != null ||
            !training.Select(t => t.TaskId).SequenceEqual(new[] { producer.Job, consumer.Job, gradient.Job }))
            throw new InvalidDataException("The phase or predecessor authorization changed across region boundaries.");
    }

    internal void VerifyOutputReuse(bool switched)
    {
        if (_inference.ToArray() is not [var producer, var consumer] || producer.Source != null ||
            producer.Job != consumer.Source || consumer.Job == producer.Job ||
            (producer.Device != consumer.Device) != switched)
            throw new InvalidDataException("A grant lost its direct predecessor or used an unexpected provider.");
    }

    internal async Task<TrainingGrant[]> VerifyTrainingAsync(RegionTrainingRecovery? recovery, CancellationToken ct)
    {
        var records = _training.ToArray();
        if (recovery != null)
        {
            var (lost, repeated) = await recovery.ProofAsync(ct);
            if (records.Length != Requester.TrainingRegions + 1 ||
                records[3] is not { Phase: "forward" } failed || failed.Lease != lost ||
                records[4] is not { Phase: "forward" } winner || winner.Job != repeated ||
                failed.Device == winner.Device || failed.Job == winner.Job || failed.Lease == winner.Lease ||
                failed.TaskId != winner.TaskId || failed.Scope != winner.Scope)
                throw new InvalidDataException("The interrupted lease did not move to a new device on the same invocation.");
            records = records.Where(record => record.Lease != lost).ToArray();
            Console.WriteLine("PASS region recovery, both wrong destinations rejected, one identical HTTP retry, " +
                "one SignalR disconnect, new device and lease, duplicate result acknowledged.");
        }
        if (_observed.Count != Requester.TrainingRegions + (recovery == null ? 0 : 1) ||
            records.Select(record => record.TaskId).Distinct().Count() != Requester.TrainingRegions ||
            records.Select(record => record.Phase).ToArray() is not ["forward", "forward", "backward", "forward", "forward", "backward"])
            throw new InvalidDataException("Expected two complete training passes and no remote weight update.");
        Console.WriteLine("PASS region training, four forward and two backward CPU grants. All updates stayed on the requester.");
        return records;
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

    internal void Verify(int submitted, bool personal, bool mixed, bool computeOnly, bool interrupted = false)
    {
        var entries = _observed.Values.ToArray();
        int owner = entries.Count(e => e.Personal);
        if (entries.Length == 0 || submitted + (interrupted ? 1 : 0) != entries.Length ||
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
            if (methodName == nameof(ITaskHubClient.OnRegionReleased))
            {
                if (args is not [RegionReleaseDto release] || !probe._observed.ContainsKey(release.LeaseId))
                    throw new InvalidDataException("A release did not match a grant.");
                Interlocked.Increment(ref probe._regionReleases);
            }
            return base.SendConnectionAsync(connectionId, methodName, args, cancellationToken);
        }
    }
}
