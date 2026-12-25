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
        long binaryBytes, FrozenPrice price, CancellationToken ct) =>
        PersistAsync(() => onnx.CreateAsync(owner, name, definition, request, binaryBytes, price, ct, id));

    public Task LanguageAsync(string owner, LanguageTaskRequest command, CancellationToken ct) =>
        // Studio uses the desktop progress channel. RunAdmission still records RequestHash for replay.
        PersistAsync(() => languages.AdmitAsync(command, owner, scope.StudioTurn == null ? scope.RequestHash : null, ct));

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
            OnnxModelBlobUri = $"https://huggingface.co/{signature.Model}/tree/{signature.Revision}#pipeline",
            RequiredRamBytes = schedule.PeakBytes,
            RequiredDiskBytes = checked(schedule.Stages.Max(s => s.DownloadBytes) + data.MaxBinaryBytes +
                PipelineSchedule.ScratchDisk(pipelines.Value))
        };
        // Prompts are consumed only after all media windows have reached the decoder.
        string? inputName = schedule.Decoder?.PromptField;
        var encoderInputs = schedule.Decoder == null ? signature.Inputs :
            schedule.Decoder.PredictsCodes ? [] : signature.Inputs.Where(f => f.Name != inputName).ToArray();
        var spec = new PipelineJob(def.Model, signature.Revision!, signature.Pipeline!, signature.ModelBytes,
            encoderInputs, signature.Outputs, def.MaxNewTokens, PipelineBundle.Runtime, schedule.ExecutionLimits);
        var descriptor = new PipelineSpec("pipeline", spec, schedule.Preferences);
        var serialized = JsonSerializer.Serialize(descriptor, JsonSerializerOptions.Web);
        var first = schedule.Stages[0];
        var plan = schedule.Distributed ? AddPlan(job, schedule, spec) : null;
        Guid? stageId = plan?.Stages.First().Id;
        if (schedule.Decoder is { PredictsCodes: true } decoder)
        {
            if (plan == null || !stageId.HasValue) throw new InvalidDataException("A code predictor requires a codec.");
            var source = new LanguageParameters(MediaPlanning.SpeechPrompt(data.Items));
            foreach (var member in LanguageStages.MediaGroup(decoder, stageId.Value, source, job.CreatedAt))
                job.Subtasks.Add(member);
            foreach (var item in schedule.Inputs)
                job.Items.Add(new TaskItem { TaskId = id, Position = item.Position });
            plan.MediaDecoderJson = JsonSerializer.Serialize(new OutputCodec(descriptor, schedule.Stages), JsonSerializerOptions.Web);
            await RunAdmission.SaveAsync(db, job, price, scope, ct);
            return;
        }
        for (int i = 0; i < schedule.Inputs.Length; i++)
        {
            var row = schedule.Inputs[i];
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
                Params = JsonSerializer.Serialize(parameters, JsonSerializerOptions.Web), ExecutionSpecJson = serialized
            };
            job.Subtasks.Add(work);
            if (row.Passage == null || i == row.Passage.First)
                job.Items.Add(new TaskItem { TaskId = id, Position = row.Position, ResultSubtaskId = plan == null ? work.Id : null });
        }
        await RunAdmission.SaveAsync(db, job, price, scope, ct);
    }

    private static ExecutionPlan AddPlan(Job job, PipelineSchedule schedule, PipelineJob spec)
    {
        var plan = new ExecutionPlan
        {
            TaskId = job.Id, CreatedAtUtc = job.CreatedAt, Status = ExecutionPlanStatus.Running,
            MicroBatchCount = schedule.Inputs.Length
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
                ModelBlobUri = job.OnnxModelBlobUri!, ModelSizeBytes = stage.DownloadBytes,
                EstimatedPeakMemoryBytes = stage.MemoryBytes, IsTerminal = terminal,
                InputNamesJson = JsonSerializer.Serialize(inputNames),
                OutputNamesJson = JsonSerializer.Serialize(outputNames),
                PredecessorIndicesJson = index == 0 ? "[]" : JsonSerializer.Serialize(new[] { index - 1 })
            });
        }
        job.ExecutionPlans.Add(plan);
        return plan;
    }
}
