using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Job = InfiniteGPU.Backend.Data.Entities.Task;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

/// <summary>One immutable run per call. TaskItems own the public order and stable IDs, including on reassignment.</summary>
internal sealed class OnnxRuns(AppDbContext db, TimeProvider time, RunContext scope,
    IOptions<DispatchOptions> dispatch, IOptions<InferenceOptions> limits)
{
    internal async Task CreateAsync(string owner, string name, TemplateDefinition definition,
        Submission request, long binaryBytes, FrozenPrice price, CancellationToken ct, Guid id)
    {
        var count = request.Jobs.Length;
        var resources = definition.Resources ?? new TaskResourceRequirementsDto();
        var job = new Job
        {
            Id = id, CreatedAt = time.GetUtcNow().UtcDateTime, Name = name, Type = TaskType.Inference,
            UserId = owner, OnnxModelBlobUri = definition.Model, RequiredRamBytes = checked(Math.Max(1, resources.RamBytes) + binaryBytes),
            RequiredDiskBytes = checked(Math.Max(1, resources.DiskBytes) + binaryBytes),
            RequiredVideoMemoryBytes = resources.VideoMemoryBytes, RequiredComputeTops = resources.MinimumComputeTops,
            RequiredNetworkMbps = resources.MinimumNetworkMbps, RequiresGpu = resources.RequiresGpu,
            RequiresNpu = resources.RequiresNpu, ResourceSafetyFactor = resources.SafetyFactor,
            OutputBindings = definition.Outputs.Select(o => new Data.Entities.TaskOutputBinding
            {
                TensorName = o.Name, PayloadType = Payload(o.Kind), FileFormat = o.Format
            }).ToList()
        };
        if (definition.Partitioning?.Enabled == true && count != 1)
            throw new AdmissionException(422, "Send one tensor batch to a partitioned graph.");
        var compiler = await OnnxCompilerAdmission.SelectAsync(db, job, scope, price, definition.Partitioning,
            binaryBytes, count, dispatch.Value, limits.Value, ct, resources.OnnxPackage);
        bool compile = compiler != null || definition.Partitioning?.Enabled == true;
        if (compile)
        {
            if (count == 1)
            {
                var parsed = JsonSerializer.Deserialize<CommandsInference>(request.Jobs[0].Parameters, InferenceRequest.Json)
                    ?? throw new InvalidRequest("Missing inference parameters.");
                job.InferenceBindings = parsed.Inference.Bindings.Select(i => new Data.Entities.TaskInferenceBinding
                {
                    TensorName = i.TensorName, PayloadType = i.PayloadType, FileUrl = i.FileUrl, Payload = i.Payload
                }).ToList();
            }
            string spec = compiler?.Spec ?? JsonSerializer.Serialize(new InferenceSpec("compile", definition.Model,
                TaskType.Inference, definition.Partitioning), InferenceRequest.Json);
            // Each independent API example owns its plan. Preserve the public input
            // position even if examples have different shapes and completion order.
            request = new Submission(null, request.Jobs.Select(item => item with { Spec = spec }).ToArray());
        }
        else if (OnnxCompilerAdmission.DeferredSpec(job, definition.Partitioning, binaryBytes, count, limits.Value) is { } pending)
        {
            request = request with { Jobs = request.Jobs.Select(item => item with { Spec = pending }).ToArray() };
        }
        await RunAdmission.SaveAsync(db, job, price, scope, ct,
            token => InsertItemsAsync(job, request, compile, compiler?.RamBytes ?? job.RequiredRamBytes, token), count);
    }

    private sealed record CommandsInference(Tasks.Commands.CreateTaskCommand.InferenceParameters Inference);

    internal static InferencePayloadType Payload(string kind) => kind switch
    {
        "json" => InferencePayloadType.Json,
        "text" => InferencePayloadType.Text,
        "binary" or "image" or "audio" => InferencePayloadType.Binary,
        _ => throw new InvalidRequest("Unsupported ONNX input type.")
    };

    internal static Definition Describe(Guid id, TemplateDefinition def) => new(id, def.Model,
        def.Inputs.Select(i => new Input(i.Name, Payload(i.Kind), i.Format, i.MaxBytes)).ToList(),
        def.Outputs.Select(o => new Output(o.Name, Payload(o.Kind), o.Format)).ToList());

    // Parameterized set inserts keep command count constant at 1 and 1024 examples. An ONNX item
    // carries one whole tensor input, so it is a data-parallel placement, never sliced again on the PC.
    private async Task InsertItemsAsync(Job task, Submission request, bool compile, long ram, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(request.Jobs, InferenceRequest.Json);
        var count = request.Jobs.Length;
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO [Subtasks] ([Id],[TaskId],[BatchGroupId],[Cooperative],[ShardIndex],[ShardCount],
                [RequiredRamBytes],[RequiredVideoMemoryBytes],[RequiredDiskBytes],[RequiredComputeTops],
                [RequiredNetworkMbps],[RequiresGpu],[RequiresNpu],[ResourceSafetyFactor],[Status],[Progress],[Params],
                [ExecutionSpecJson],[OnnxModelBlobUri],[CreatedAt],[RequiresReassignment],[PriorAttempts],[Pipeline])
            SELECT j.[id],t.[Id],{request.Batch},0,j.[idx],{count},
                {ram},{(compile ? 0L : task.RequiredVideoMemoryBytes)},t.[RequiredDiskBytes],{(compile ? 0d : task.RequiredComputeTops)},
                t.[RequiredNetworkMbps],{(!compile && task.RequiresGpu)},{(!compile && task.RequiresNpu)},t.[ResourceSafetyFactor],
                0,0,j.[parameters],j.[spec],t.[OnnxModelBlobUri],t.[CreatedAt],0,0,0
            FROM [Tasks] AS t
            CROSS JOIN OPENJSON({payload}) WITH (
                [id] uniqueidentifier 'strict $.id', [idx] int 'strict $.index',
                [parameters] nvarchar(max) 'strict $.parameters', [spec] nvarchar(max) 'strict $.spec'
            ) AS j WHERE t.[Id]={task.Id} AND t.[UserId]={task.UserId};
            INSERT INTO [TaskItems] ([TaskId],[Position],[PublicId],[ResultSubtaskId])
            SELECT [TaskId],[ShardIndex],[Id],[Id] FROM [Subtasks] WHERE [TaskId]={task.Id};
            """, ct);
        if (inserted != 2 * count) throw new InvalidOperationException("The whole batch must be admitted atomically.");
    }
}
