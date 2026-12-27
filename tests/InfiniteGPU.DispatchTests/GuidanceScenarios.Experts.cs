using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // The solver handoff must negotiate a different receipt even when both
    // adjacent intervals use the very same PCs, with their roles reversed.
    private async Task GuidanceIntervalsAsync()
    {
        await using var db = database.Open();
        var service = database.Service(db, artifacts: new Verifier { Available = true });
        var a = await ConnectAsync(db, "high", Requester, GuidanceHardware());
        var b = await ConnectAsync(db, "low", Requester, GuidanceHardware());
        LiveWorkers.Register(a);
        LiveWorkers.Register(b);
        try
        {
            var profile = PairProfile with { Required = true };
            var program = new PipelineParameters(
                new PipelineJob("test/dual", new string('b', 40), "text-to-video", 2048,
                    [new("prompt", "text")], [new("label", "text")], 4, PipelineBundle.ComponentRuntime,
                    new() { DiffusionSteps = profile.Steps, DiffusionSeed = 42 }),
                new() { ["prompt"] = JsonSerializer.SerializeToElement("short") },
                new([
                    new(0, 1, GiB, 512),
                    new(1, 1, GiB, 512) { Guidance = profile with { End = 1 } },
                    new(2, 1, GiB, 512) { Guidance = profile with { Block = 2, First = 1, Scale = 3.5 } },
                    new(3, 2, GiB, 512)
                ]));
            var job = await ActivationPlanAsync(db, 4, personal: true, model: program);
            Guid? previous = null;
            for (int stage = 0; stage < 4; stage++)
            {
                var jobForStage = await db.Subtasks.AsNoTracking().SingleAsync(s => s.TaskId == job.TaskId &&
                    s.Status == SubtaskStatus.Pending, _ct);
                var parameters = ReadGuided(jobForStage.Params);
                var partition = Present(parameters.Partition);
                bool paired = stage is 1 or 2;
                Require(partition.Index == stage && parameters.GuidanceSeat == null &&
                    (partition.Input != null) == (stage != 0) &&
                    jobForStage.ExecutionSpecJson.StartsWith(PipelineSpec.GuidancePrefix, StringComparison.Ordinal) == paired);
                var owner = stage < 2 ? a : b;
                var leader = await AcceptAsync(service, jobForStage, owner);
                Advance(3);
                var report = stage == 3 ? LastReport(jobForStage.Id, leader.LeaseId) :
                    ActivationReport(job.TaskId, jobForStage.Id, leader.LeaseId, [GuidedOutput]);
                if (paired)
                {
                    var route = Present(await service.ReserveGuidanceAsync(leader, _ct));
                    var helper = Lease(route.Grant);
                    Advance(3);
                    Require(helper.DeviceId == (stage == 1 ? b.Id : a.Id));
                    var proof = new GuidanceReceiptDto(helper.SubtaskId, helper.LeaseId, jobForStage.Id,
                        route.Receipt, report.Metrics);
                    if (previous is { } stale)
                        Require(!await service.ConfirmGuidanceAsync(helper, proof with { Receipt = stale }, _ct));
                    Require(await service.ConfirmGuidanceAsync(helper, proof, _ct));
                    previous = route.Receipt;
                }
                Require(Present(await service.CompleteSubtaskAsync(leader, report, _ct)).TaskCompleted == (stage == 3));
            }
            Require(await db.Subtasks.CountAsync(s => s.TaskId == job.TaskId &&
                s.Status == SubtaskStatus.Completed && s.PendingActivationId == null, _ct) == 6);
            Console.WriteLine("PASS guidance across two consecutive experts, reversed roles, stale receipt rejected.");
        }
        finally
        {
            LiveWorkers.Remove(a);
            LiveWorkers.Remove(b);
        }
    }
}
