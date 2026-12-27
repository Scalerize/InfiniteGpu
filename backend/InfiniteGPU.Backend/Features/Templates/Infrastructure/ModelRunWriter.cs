using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Job = InfiniteGPU.Backend.Data.Entities.Task;
using Subtask = InfiniteGPU.Backend.Data.Entities.Subtask;
using ExecutionPlan = InfiniteGPU.Backend.Data.Entities.ExecutionPlan;
using ExecutionStage = InfiniteGPU.Backend.Data.Entities.ExecutionStage;
using TaskItem = InfiniteGPU.Backend.Data.Entities.TaskItem;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class ModelRunWriter(AppDbContext db, TimeProvider time, RunContext scope,
    OnnxRuns onnx, LanguageTaskHandler languages, Microsoft.Extensions.Options.IOptions<PipelineLimits> pipelines) : IModelRunWriter
{
    public Definition Describe(Guid id, TemplateDefinition definition) => OnnxRuns.Describe(id, definition);

    public Task OnnxAsync(string owner, Guid id, string name, TemplateDefinition definition, Submission request,
        OnnxWorkingSet memory, FrozenPrice price, CancellationToken ct) =>
        PersistAsync(() => onnx.CreateAsync(owner, name, definition, request, memory, price, ct, id));

    public Task LanguageAsync(string owner, DecoderSubmission decoder, CancellationToken ct) =>
        // Studio uses the desktop progress channel. RunAdmission still records RequestHash for replay.
        PersistAsync(() => languages.AdmitAsync(decoder.Command, owner, scope.StudioTurn == null ? scope.RequestHash : null,
            ct, decoder.Pipeline));

    public Task PipelineAsync(string owner, Guid id, string name, TemplateDefinition definition, BoundInputs data,
        ModelSignature signature, PipelineSchedule schedule, FrozenPrice price, CancellationToken ct) =>
        PersistAsync(() => SubmitPipelineAsync(owner, id, name, definition, data, signature, schedule, price, ct));

    private async Task PersistAsync(Func<Task> write)
    {
        try { await write(); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.ChangeTracker.Clear();
            throw new AdmissionException(409, "This request ID is already in use.");
        }
    }

    private async Task SubmitPipelineAsync(string owner, Guid id, string name, TemplateDefinition def, BoundInputs data,
        ModelSignature signature, PipelineSchedule schedule, FrozenPrice price, CancellationToken ct)
    {
        var job = new Job
        {
            Id = id, UserId = owner, Name = name, Type = TaskType.Inference, CreatedAt = time.GetUtcNow().UtcDateTime,
            OnnxModelBlobUri = ComponentSelection.Uri(signature.Model, signature.Revision!, signature.ComponentPins, signature.Adapter),
            RequiredRamBytes = schedule.PeakBytes,
            RequiredDiskBytes = checked(schedule.Stages.Max(s => s.DownloadBytes) + data.MaxBinaryBytes +
                PipelineSchedule.ScratchDisk(pipelines.Value))
        };
        // Prompts are consumed only after all media windows have reached the decoder.
        string? inputName = schedule.Decoder?.PromptField;
        var encoderInputs = EncoderInputs(schedule, signature.Inputs);
        var spec = new PipelineJob(def.Model, signature.Revision!, signature.Pipeline!, signature.ModelBytes,
            encoderInputs, signature.Outputs, def.MaxNewTokens,
            signature.Runtime == PipelineBundle.ComponentRuntime ? PipelineBundle.ComponentRuntime : PipelineBundle.Runtime,
            schedule.ExecutionLimits)
            { ExtendedStreaming = schedule.ExtendedStreaming, ComponentPins = signature.ComponentPins };
        // Without live offers, the preview minimizes the peak by splitting at legal
        // block boundaries. Do not start a cheap first block before fitting its successors.
        bool awaiting = schedule.Deferred != null && (schedule.Distributed || schedule.RequiresTensorProtocol);
        var descriptor = new PipelineSpec("pipeline", spec, schedule.Preferences)
            { TensorSections = schedule.RequiresTensorProtocol, AwaitingCapacity = awaiting };
        var serialized = JsonSerializer.Serialize(descriptor, JsonSerializerOptions.Web);
        string? pending = schedule.Deferred is { } deferred
            ? JsonSerializer.Serialize(new WaitingPipelineSpec(deferred, spec, schedule.Preferences)
                { AwaitingCapacity = awaiting }, JsonSerializerOptions.Web)
            : null;
        var first = schedule.Stages[0];
        var plan = schedule.Distributed && !awaiting ? BuildPlan(job.Id, job.CreatedAt, job.OnnxModelBlobUri, schedule,
            spec, schedule.Inputs.Length) : null;
        if (plan != null) job.ExecutionPlans.Add(plan);
        Guid? stageId = plan?.Stages.First().Id;
        if (schedule.Decoder is { PredictsCodes: true })
        {
            if (plan == null || !stageId.HasValue) throw new InvalidDataException("A code predictor requires a codec.");
            foreach (var member in CodePredictors(plan, schedule, descriptor, job.CreatedAt))
                job.Subtasks.Add(member);
            foreach (var item in schedule.Inputs)
                job.Items.Add(new TaskItem { TaskId = id, Position = item.Position });
            await RunAdmission.SaveAsync(db, job, price, scope, ct);
            return;
        }
        for (int i = 0; i < schedule.Inputs.Length; i++)
        {
            var row = schedule.Inputs[i];
            if (schedule.Decoder?.TextOnly?[i] == true)
            {
                // Keep the original result position but do not reserve a vision worker for this row.
                job.Items.Add(new TaskItem { TaskId = id, Position = row.Position });
                continue;
            }
            var fields = row.Fields;
            if (inputName != null && fields.ContainsKey(inputName))
            {
                fields = new(row.Fields, StringComparer.Ordinal);
                fields.Remove(inputName);
            }
            var parameters = new PipelineParameters(spec, fields,
                plan == null ? null : new PipelinePartition(schedule.Stages, MaxWindows: schedule.MaxWindows), row.Passage,
                MatrixWorkspaceBytes: plan == null ? first.MatrixWorkspaceBytes : 0)
                { StreamFromBytes = plan == null ? first.StreamFromBytes : 0 };
            var work = new Subtask
            {
                TaskId = id, CreatedAt = job.CreatedAt, Pipeline = true, ShardIndex = i, ShardCount = schedule.Inputs.Length,
                OnnxModelBlobUri = job.OnnxModelBlobUri, RequiredRamBytes = first.MemoryBytes,
                RequiredDiskBytes = job.RequiredDiskBytes - schedule.Stages.Max(s => s.DownloadBytes) + first.DownloadBytes,
                ExecutionStageId = stageId, BatchGroupId = plan?.Id, PreferredDeviceId = descriptor.Preferred(0),
                ResourceSafetyFactor = PipelineSchedule.Safety,
                Params = JsonSerializer.Serialize(parameters, JsonSerializerOptions.Web),
                ExecutionSpecJson = i == 0 ? pending ?? serialized : serialized
            };
            job.Subtasks.Add(work);
            if (row.Passage == null || i == row.Passage.First)
                job.Items.Add(new TaskItem { TaskId = id, Position = row.Position, ResultSubtaskId = plan == null ? work.Id : null });
        }
        await RunAdmission.SaveAsync(db, job, price, scope, ct);
    }

    internal static ModelField[] EncoderInputs(PipelineSchedule schedule, ModelField[] fields) =>
        schedule.Decoder == null ? fields : schedule.Decoder.PredictsCodes ? [] :
            fields.Where(f => f.Name != schedule.Decoder.PromptField).ToArray();

    internal static Subtask[] CodePredictors(ExecutionPlan plan, PipelineSchedule schedule, PipelineSpec descriptor,
        DateTime created)
    {
        if (schedule.Decoder is not { PredictsCodes: true } decoder)
            throw new InvalidDataException("A code predictor requires a codec.");
        var inputs = Array.ConvertAll(schedule.Inputs, row => row.Fields);
        var source = new LanguageParameters(MediaPlanning.SpeechPrompt(inputs));
        plan.MediaDecoderJson = JsonSerializer.Serialize(new OutputCodec(descriptor, schedule.Stages), JsonSerializerOptions.Web);
        return LanguageStages.MediaGroup(decoder, plan.Stages.First().Id, source, created);
    }

    internal static ExecutionPlan BuildPlan(Guid id, DateTime created, string uri, PipelineSchedule schedule,
        PipelineJob spec, int countItems)
    {
        var plan = new ExecutionPlan
        {
            TaskId = id, CreatedAtUtc = created, Status = ExecutionPlanStatus.Running,
            MicroBatchCount = countItems
        };
        if (schedule.Decoder is { PredictsCodes: false } decoder)
        {
            var prompts = schedule.Inputs.Select(row =>
                decoder.PromptField is { } field && row.Fields.TryGetValue(field, out var value)
                ? value.GetString() : null).ToArray();
            plan.MediaDecoderJson = JsonSerializer.Serialize(new TerminalDecoder(decoder, prompts), JsonSerializerOptions.Web);
        }
        int count = schedule.Stages.Length + (schedule.Assembly != null ? 1 : 0);
        for (int index = 0; index < count; index++)
        {
            bool assembly = index == schedule.Stages.Length;
            bool terminal = index == count - 1;
            var stage = assembly ? schedule.Assembly! : schedule.Stages[index];
            string[] inputNames = index == 0 ? schedule.Decoder is { PredictsCodes: true } ? ["text"] :
                spec.Inputs.Select(f => f.Name).ToArray() : [assembly ? "audio" : "activation"];
            string[] outputNames = terminal || index == schedule.Stages.Length - 1
                ? spec.Outputs.Select(f => f.Name).ToArray() : ["activation"];
            plan.Stages.Add(new ExecutionStage
            {
                ExecutionPlanId = plan.Id, Index = index, TopologyLevel = index,
                ModelBlobUri = uri, ModelSizeBytes = stage.DownloadBytes,
                EstimatedPeakMemoryBytes = stage.MemoryBytes, IsTerminal = terminal,
                InputNamesJson = JsonSerializer.Serialize(inputNames),
                OutputNamesJson = JsonSerializer.Serialize(outputNames),
                PredecessorIndicesJson = index == 0 ? "[]" : JsonSerializer.Serialize(new[] { index - 1 })
            });
        }
        return plan;
    }
}
