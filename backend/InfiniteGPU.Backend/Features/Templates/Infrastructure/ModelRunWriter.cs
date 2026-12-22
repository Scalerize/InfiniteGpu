using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Job = InfiniteGPU.Backend.Data.Entities.Task;
using Subtask = InfiniteGPU.Backend.Data.Entities.Subtask;
using TaskItem = InfiniteGPU.Backend.Data.Entities.TaskItem;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class ModelRunWriter(AppDbContext db, TimeProvider time, RunContext scope,
    OnnxRuns onnx, LanguageTaskHandler languages, Microsoft.Extensions.Options.IOptions<PipelineLimits> pipelines) : IModelRunWriter
{
    private sealed record PipelineSpec(string RunMode, PipelineJob Pipeline);

    public Definition Describe(Guid id, TemplateDefinition definition) => OnnxRuns.Describe(id, definition);

    public Task OnnxAsync(string owner, Guid id, string name, TemplateDefinition definition, Submission request,
        long binaryBytes, FrozenPrice price, CancellationToken ct) =>
        PersistAsync(() => onnx.CreateAsync(owner, name, definition, request, binaryBytes, price, ct, id));

    public Task LanguageAsync(string owner, LanguageTaskRequest command, CancellationToken ct) =>
        PersistAsync(() => languages.AdmitAsync(command, owner, scope.RequestHash, ct));

    public Task PipelineAsync(string owner, Guid id, string name, TemplateDefinition definition, BoundInputs data,
        ModelSignature signature, long ram, FrozenPrice price, CancellationToken ct) =>
        PersistAsync(() => SubmitPipelineAsync(owner, id, name, definition, data, signature, ram, price, ct));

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
        ModelSignature signature, long ram, FrozenPrice price, CancellationToken ct)
    {
        var job = new Job
        {
            Id = id, UserId = owner, Name = name, Type = TaskType.Inference, CreatedAt = time.GetUtcNow().UtcDateTime,
            OnnxModelBlobUri = $"https://huggingface.co/{signature.Model}/tree/{signature.Revision}#pipeline",
            RequiredRamBytes = ram, RequiredDiskBytes = signature.ModelBytes + data.MaxBinaryBytes + (256L << 20)
        };
        var spec = new PipelineJob(def.Model, signature.Revision!, signature.Pipeline!, signature.ModelBytes,
            signature.Inputs, signature.Outputs, def.MaxNewTokens, PipelineBundle.Runtime, pipelines.Value);
        var serialized = JsonSerializer.Serialize(new PipelineSpec("pipeline", spec), JsonSerializerOptions.Web);
        for (int index = 0; index < data.Items.Length; index++)
        {
            var work = new Subtask
            {
                TaskId = id, CreatedAt = job.CreatedAt, Pipeline = true, ShardIndex = index, ShardCount = data.Items.Length,
                OnnxModelBlobUri = job.OnnxModelBlobUri, RequiredRamBytes = ram, RequiredDiskBytes = job.RequiredDiskBytes,
                Params = JsonSerializer.Serialize(new PipelineParameters(spec, data.Items[index]), JsonSerializerOptions.Web),
                ExecutionSpecJson = serialized
            };
            job.Subtasks.Add(work);
            job.Items.Add(new TaskItem { TaskId = id, Position = index, ResultSubtaskId = work.Id });
        }
        await RunAdmission.SaveAsync(db, job, price, scope, ct);
    }
}
