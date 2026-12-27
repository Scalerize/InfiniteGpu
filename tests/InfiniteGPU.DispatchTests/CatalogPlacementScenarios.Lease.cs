using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record CatalogStage(Guid Id, Guid Plan, int Index, string Model, long Memory, long Download,
        string Inputs, string Outputs, string Predecessors, bool Terminal);

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<CatalogStage>> ReadCatalogStages =
        EF.CompileAsyncQuery((AppDbContext db, Guid id) =>
            db.ExecutionStages.AsNoTracking().Where(s => s.ExecutionPlan.TaskId == id &&
                    s.ExecutionPlan.Status == ExecutionPlanStatus.Running && s.ExecutionPlan.MicroBatchCount == 1)
                .OrderBy(s => s.Index)
                .Select(s => new CatalogStage(s.Id, s.ExecutionPlanId, s.Index, s.ModelBlobUri,
                    s.EstimatedPeakMemoryBytes, s.ModelSizeBytes, s.InputNamesJson, s.OutputNamesJson,
                    s.PredecessorIndicesJson, s.IsTerminal)));

    private sealed partial class FileScenarios
    {
        private static long CatalogFixedDisk(WaitingPipelineSpec pending) =>
            checked(pending.DeferredPipeline.Sizes.MaxBinaryBytes + PipelineSchedule.ScratchDisk(pending.DeferredPipeline.Policy));

        private async Task CheckCatalogLeaseAsync(AppDbContext db, Guid id, ModelSignature signature,
            CatalogPlan initial, FrozenPrice price, WaitingPipelineSpec pending, PipelineBundle bundle,
            CatalogPlacementFleet fleet, PipelineSchedule schedule)
        {
            var fitted = Present(await ReadCatalogPlan(db, id, ct));
            var spec = Present(JsonSerializer.Deserialize<PipelineSpec>(fitted.Spec, JsonSerializerOptions.Web));
            var stages = await ReadCatalogStages(db, id).ToArrayAsync(ct);
            long fixedDisk = CatalogFixedDisk(pending);
            var first = schedule.Stages[0];
            Require(fitted.Step == initial.Step && fitted.Personal == initial.Personal && fitted.Mixed == initial.Mixed &&
                fitted.Model == initial.Model && fitted.Price == initial.Price && fitted.Maximum == price.Maximum &&
                !fitted.Synthetic && fitted.Key == null && !spec.AwaitingCapacity &&
                spec.TensorSections == schedule.RequiresTensorProtocol &&
                fitted.FirstStage == first.MemoryBytes && fitted.Ram == schedule.PeakBytes &&
                fitted.Disk == fixedDisk + schedule.Stages.Max(s => s.DownloadBytes));
            CheckCatalogOperation(signature, spec.Pipeline);
            var available = await fleet.OffersAsync();
            VerifyCatalogStages(signature, schedule, spec, stages, available, fixedDisk, fitted, fleet);

            await fleet.RejectExcludedAsync();
            var grant = (await fleet.Dispatch.ReserveConnectedAsync(ct)).Single();
            var work = grant.Subtask;
            var selected = fleet.Device(work.DeviceId!.Value);
            var pc = Present(selected.Capabilities);
            var cap = available.Single(d => d.Id == selected.Id);
            bool own = selected.ProviderId == Requester;
            Require(grant.LeaseId != Guid.Empty && grant.ConnectionId == selected.ConnectionId &&
                work.TaskId == id && work.Id == initial.Step && work.Pipeline && !work.Cooperative &&
                work.AssignedProviderId == selected.ProviderId && work.Task.UserId == Requester &&
                work.Task.Personal == initial.Personal && work.Task.Mixed == initial.Mixed &&
                work.Task.EstimatedCost == initial.Maximum && work.Task.ReferenceHourly == price.ConservativeHourly &&
                (own ? initial.Personal || initial.Mixed : !initial.Personal && !pc.PersonalOnly &&
                    pc.MinimumGrossHourly <= price.ConservativeHourly));
            Require(work.OnnxModelBlobUri == fitted.Model && work.ExecutionSpecJson == fitted.Spec &&
                work.PreferredDeviceId == spec.Preferred(0) && work.ResourceSafetyFactor == PipelineSchedule.Safety &&
                work.RequiredRamBytes == first.MemoryBytes && work.RequiredDiskBytes == first.DownloadBytes + fixedDisk &&
                work.RequiredRamBytes <= cap.MemoryBytes && work.RequiredDiskBytes <= cap.DiskBytes &&
                work.RequiredVideoMemoryBytes == 0 && !work.RequiresGpu && !work.RequiresNpu);
            var sent = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Params, JsonSerializerOptions.Web));
            var original = Present(JsonSerializer.Deserialize<PipelineParameters>(initial.Parameters, JsonSerializerOptions.Web));
            CheckCatalogOperation(signature, sent.Pipeline);
            Require(sent.Inputs.Count == original.Inputs.Count && sent.Inputs.All(pair =>
                original.Inputs.TryGetValue(pair.Key, out var value) && JsonElement.DeepEquals(pair.Value, value)));
            var job = sent.Pipeline;
            var program = bundle.ForAssignment(job.Pipeline, job.MaxNewTokens, sent.Partition?.ValidateStages(), job.Runtime);
            int blocks = Present(program.Layout).ForProgram(program.Program).Blocks.Length;
            Require(new PipelinePartition(schedule.Stages).ValidateStages() == blocks);
            if (schedule.Distributed)
            {
                var part = Present(sent.Partition);
                Require(work.ExecutionStageId == stages[0].Id && work.BatchGroupId == stages[0].Plan &&
                    part.Index == 0 && part.Input == null && part.MaxWindows == schedule.MaxWindows &&
                    part.Stages.SequenceEqual(schedule.Stages));
            }
            else
                Require(work.ExecutionStageId == null && work.BatchGroupId == null && sent.Partition == null &&
                    sent.MatrixWorkspaceBytes == first.MatrixWorkspaceBytes && sent.StreamFromBytes == first.StreamFromBytes);
            Require(await TestQueries.State(db, work.Id, ct) is { Parent: TaskState.InProgress,
                Status: SubtaskStatus.Assigned, Leases: 1, LiveLeases: 1, Result: null, Earnings: 0, Debits: 0 });
            Require((await fleet.Dispatch.ReserveConnectedAsync(ct)).Count == 0);
            Console.WriteLine($"    LEASE V{pc.ProtocolVersion} {(own ? "own" : "shared")} " +
                $"blocks={blocks} stages={schedule.Stages.Length} tensor={schedule.Stages.Count(s => s.Tensor != null)} " +
                $"peak={fitted.Ram} first={work.RequiredRamBytes}/{cap.MemoryBytes} disk={work.RequiredDiskBytes}/{cap.DiskBytes} " +
                $"USD {FrozenPrice.Usd(fitted.Maximum)} hourly={FrozenPrice.Usd(pc.MinimumGrossHourly)}/{FrozenPrice.Usd(price.ConservativeHourly)}");
        }

        private static void VerifyCatalogStages(ModelSignature signature, PipelineSchedule schedule, PipelineSpec spec,
            CatalogStage[] rows, PipelineDevice[] devices, long fixedDisk, CatalogPlan fitted, CatalogPlacementFleet fleet)
        {
            Require(rows.Length == (schedule.Distributed ? schedule.Stages.Length : 0));
            for (int i = 0; i < schedule.Stages.Length; ++i)
            {
                var stage = schedule.Stages[i];
                var pc = devices.Single(d => d.Id == spec.Preferred(i));
                Require(stage.MemoryBytes > 0 && stage.MemoryBytes <= pc.MemoryBytes &&
                    stage.DownloadBytes >= 0 && stage.DownloadBytes + fixedDisk <= pc.DiskBytes);
                if (!schedule.Distributed) continue;
                var row = rows[i];
                bool terminal = i == rows.Length - 1;
                string[] inputs = i == 0 ? signature.Inputs.Select(f => f.Name).ToArray() : ["activation"];
                string[] outputs = terminal ? signature.Outputs.Select(f => f.Name).ToArray() : ["activation"];
                Require(row.Index == i && row.Plan == rows[0].Plan && row.Terminal == terminal &&
                    row.Model == fitted.Model && row.Memory == stage.MemoryBytes && row.Download == stage.DownloadBytes &&
                    row.Predecessors == (i == 0 ? "[]" : $"[{i - 1}]") &&
                    row.Inputs == JsonSerializer.Serialize(inputs) && row.Outputs == JsonSerializer.Serialize(outputs));
            }
            var loads = schedule.Stages.Select((stage, index) => (stage, id: spec.Preferred(index)!.Value))
                .GroupBy(s => s.id);
            foreach (var group in loads)
            {
                var device = devices.Single(d => d.Id == group.Key);
                var owner = fleet.Device(group.Key).ProviderId == Requester ? "own" : "shared";
                Console.WriteLine($"    preferred {owner} PC: {group.Count()} stages, " +
                    $"peak={group.Max(s => s.stage.MemoryBytes)}/{device.MemoryBytes}, " +
                    $"disk={fixedDisk + group.Max(s => s.stage.DownloadBytes)}/{device.DiskBytes}");
            }
        }
    }
}
