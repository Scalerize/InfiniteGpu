using System.Text.Json;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

internal static class LanguageStages
{
    internal static LanguageStageDto[] Describe(HubRevision model, Workload work, IReadOnlyList<StagePlacement> parts,
        IReadOnlyList<WorkerOffer> offers)
    {
        var shape = model.Config.Shape;
        var reservations = WorkerProfile.StorageReservations(shape, work, parts, offers);
        return parts.Select((p, index) => new LanguageStageDto(model.Repository, model.Commit, index,
            parts.Count, p.Layers.Start, p.Layers.Count, shape.Layers, p.PeakBytes,
            reservations?[index] ?? PipelinePlanner.DiskBytes(shape, work, p.Layers), work.AdapterRank)
            { Tensor = DescribeSlice(model, work, p.Layers.Slice) }).ToArray();
    }

    private static LanguageTensorDto? DescribeSlice(HubRevision model, Workload work, TensorSlice? slice) => slice == null ? null :
        new(slice.FirstHead, slice.Heads, slice.FirstKeyValueHead, slice.KeyValueHeads, slice.FirstNeuron,
            slice.Neurons, slice.FirstToken, slice.TokenCount,
            DecoderPlacement.MinimumProtocol(model.Config.Shape, work, true, model.RequiresZip64Reader),
            GradientReduction: work.Training ? "sum" : null);

    internal static Subtask[] Projected(MediaDecoder schedule, Guid terminal, ProjectedInput[] inputs,
        long bytes, DateTime now)
    {
        var work = schedule.Job.Workload with { LeaderMediaFileBytes = bytes };
        var layout = schedule.Layout ?? throw new InvalidDataException("Missing projected input layout.");
        var source = new LanguageParameters(null) { Media = new(layout, inputs) };
        var windows = ProjectedMedia.Windows(schedule.Job, inputs, schedule.ExpectedWindows);
        var job = schedule.Job with
        {
            Workload = work, SourceWindows = windows.Count, ExplicitLanguageWindows = windows.Explicit,
            SourceRowsByWindow = windows.Rows, WindowsByItem = windows.PerItem
        };
        job.ValidatePurpose();
        return MediaGroup(schedule with { Job = job }, terminal, source, now);
    }

    internal static Subtask[] MediaGroup(MediaDecoder schedule, Guid stageId, LanguageParameters source, DateTime now)
    {
        var job = schedule.Job;
        var work = job.Workload;
        var shape = job.Model.Config.Shape;
        var members = new Subtask[job.Layers.Length];
        for (int i = 0; i < members.Length; i++)
        {
            var range = job.Layers[i];
            var stage = new LanguageStageDto(job.Model.Repository, job.Model.Commit, i, members.Length,
                range.Start, range.Count, shape.Layers, PipelinePlanner.EstimateBytes(shape, work, range),
                schedule.DiskReservations?[i] ?? PipelinePlanner.DiskBytes(shape, work, range), work.AdapterRank)
                { Tensor = DescribeSlice(job.Model, work, range.Slice) };
            var member = Create(job, stage, schedule.Preferred[i], now, source: i == 0 ? source : null);
            member.ExecutionStageId = stageId;
            members[i] = member;
        }
        return members;
    }

    internal static Subtask Create(ClusterJob job, LanguageStageDto stage, Guid? preferred, DateTime now,
        Guid? resume = null, DeferredPlacement? deferred = null, LanguageParameters? source = null)
    {
        int index = stage.Index;
        var slice = job.Layers[index].Slice;
        if (slice != null && stage.Tensor == null) stage = stage with { Tensor = DescribeSlice(job.Model, job.Workload, slice) };
        bool adapter = TensorTraining.OwnsCheckpoint(job.Workload, job.Layers[index]);
        bool codes = job.Model.Config.Hybrid?.Feedback != null;
        var partition = new SubtaskDto.PartitionDto
        {
            PartitionKey = $"{job.TaskId:N}:{index}", TopologyLevel = index,
            IsTerminal = adapter || index == 0 && !codes,
            OutputNames = adapter ? ["adapter"] : index != 0 ? [] : codes
                ? Enumerable.Range(0, job.SequenceCount).Select(n => PipelinePartition.OutputName(n, job.SequenceCount)).ToArray()
                : [job.JsonLines ? "texts" : "text"]
        };
        var spec = new LanguageSpec("language-stage", stage, job,
            new SubtaskDto.ExecutionSpecDto.ShardDescriptorDto
            {
                Index = index, Count = stage.Count, Fraction = slice == null
                    ? (decimal)stage.LayerCount / stage.TotalLayers
                    : slice.Fraction(job.Model.Config.Shape)
            },
            partition, resume, index == 0 ? deferred : null);
        if (slice != null) spec = spec with { TensorEffort = spec.Shard.Fraction * stage.TotalLayers };
        if (job.Workload.LeaderMediaFileBytes > 0 || codes)
        {
            // The upstream media stages are weighted by bytes of assigned model data per input.
            // Keep the same unit for the shared decoder. Downloads and activations earn no credit.
            var shape = job.Model.Config.Shape;
            long bytes = slice == null ? PipelinePlanner.StoredBytes(shape, job.Workload, job.Layers[index]) :
                Math.Max(1L, (long)decimal.Round(PipelinePlanner.ModelBytes(shape,
                    job.Workload.SourceWeightBytes ?? job.Workload.WeightBytes) * spec.Shard.Fraction));
            spec = spec with { MediaEffort = checked(bytes * job.DecoderSequences),
                CodebookFiles = codes && index == 0 ? job.SequenceCount : null };
        }
        return new Subtask
        {
            TaskId = job.TaskId, BatchGroupId = job.TaskId, Cooperative = true, CreatedAt = now,
            ShardIndex = index, ShardCount = stage.Count, RequiredRamBytes = stage.PeakBytes,
            RequiredDiskBytes = stage.DiskBytes, ResourceSafetyFactor = 0.8m,
            PreferredDeviceId = preferred,
            OnnxModelBlobUri = deferred is { Queued: true } ? null
                : slice != null ? LanguageStageDto.TensorKey(stage.Model, stage.Revision, slice.Index == 0,
                    slice.FirstHead, slice.Heads, slice.FirstNeuron, slice.Neurons, slice.FirstToken, slice.TokenCount)
                : job.Model.Config.Shape.RequiresTensorProtocol
                    ? LanguageStageDto.TensorLayerKey(stage.Model, stage.Revision, stage.FirstLayer, stage.LayerCount)
                : LanguageStageDto.CacheKey(stage.Model, stage.Revision, stage.FirstLayer, stage.LayerCount),
            Params = JsonSerializer.Serialize(source ?? new LanguageParameters(null), LanguageStore.Json),
            ExecutionSpecJson = JsonSerializer.Serialize(spec, LanguageStore.Json)
        };
    }
}
