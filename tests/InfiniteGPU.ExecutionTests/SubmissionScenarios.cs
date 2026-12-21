using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Tasks.Handlers;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.ExecutionTests;

internal static class SubmissionScenarios
{
    private sealed class Estimator(int expected = 1) : ITaskResourceEstimator
    {
        private readonly TaskCompletionSource _start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async Task<TaskResourceRequirementsDto> EstimateAsync(string ownerId, TaskType type,
            IEnumerable<string?> artifacts, TaskResourceRequirementsDto? requested, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) == expected) _start.TrySetResult();
            await _start.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return new TaskResourceRequirementsDto { RamBytes = 1 << 20 };
        }
    }

    public static async Task RunAsync(TestDatabase db)
    {
        var ct = db.Token;
        const string owner = "fixture-author";
        const string other = "fixture-neighbour";
        await using var seed = db.Open();
        seed.Users.AddRange(new[] { owner, other }.Select(id =>
            new Entity.ApplicationUser { Id = id, UserName = id, Balance = 20, IsActive = true }));
        await seed.SaveChangesAsync(ct);
        seed.ChangeTracker.Clear();
        var services = new ServiceCollection().AddLogging();
        services.AddSignalR();
        await using var provider = services.BuildServiceProvider();
        var hub = provider.GetRequiredService<IHubContext<TaskHub, ITaskHubClient>>();
        async Task<TaskDto> Send(CreateTaskCommand cmd, Estimator estimate)
        {
            await using var session = db.Open();
            var handler = new CreateTaskCommandHandler(session, NullLogger<CreateTaskCommandHandler>.Instance,
                hub, db.Service(session), estimate);
            return await handler.Handle(cmd, ct);
        }

        foreach (int count in new[] { 1, 100 })
        {
            var id = Guid.NewGuid();
            var work = Guid.NewGuid();
            var cmd = new CreateTaskCommand(owner, id, "immutable",
                ArtifactReference.Create(id, work, TaskUploadFileType.Model, "model", "onnx"),
                null, null, null, TaskType.Inference, false, work,
                new()
                {
                    Bindings = Enumerable.Range(0, count).Select(i =>
                        new CreateTaskCommand.InferenceParameters.InferenceBinding($"x{i}", InferencePayloadType.Json,
                            "[1]", null)).ToArray(),
                    Outputs = [new("y", InferencePayloadType.Json, null)]
                }, null, null, null);
            var barrier = new Estimator(4);
            var tasks = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(cmd, barrier)));
            Require(tasks.All(t => t.Id == id && t.SubtasksCount == 1 && t.Inference?.Bindings.Count == count));
            Require(await seed.Subtasks.CountAsync(s => s.TaskId == id, ct) == 1);
            Require(barrier.Calls == 4);
            db.Sql.Reset();
            var replay = await Send(cmd, barrier);
            Require(replay.Id == id && replay.SubtasksCount == 1 && barrier.Calls == 4);
            Require(db.Sql.Statements.Length == 4, "Replay uses admission + task + inputs + outputs.");
            Console.WriteLine($"PASS submission: 4 concurrent attempts, one work item, {count} bindings, replay in 4 reads.");
            await ThrowsAsync<SubmissionConflictException>(() => Send(cmd with { Name = "wrong" }, barrier));
            await ThrowsAsync<SubmissionConflictException>(() => Send(cmd with { UserId = other }, new Estimator()));
            await ThrowsAsync<SubmissionConflictException>(() => Send(cmd with { TaskId = Guid.NewGuid() }, new Estimator()));
            Require(await seed.Tasks.CountAsync(t => t.UserId == other, ct) == 0);
        }
    }
}
