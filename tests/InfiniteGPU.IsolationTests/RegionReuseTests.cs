using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Formats.Onnx;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static async Task VerifyRegionReuseAsync()
    {
        var settings = Settings();
        var model = RegionModel.Compile(new TensorRegion(
            [new(ScalarType.Float32, [1, 1]), new(ScalarType.Float32, [1, 1])],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1])], [2], 1024), default);
        var header = NumpyHeader.Create("<f4", [1, 1]);
        byte[] Npy(float value) => [.. header, .. BitConverter.GetBytes(value)];
        var weight = Npy(3);
        var device = Guid.NewGuid();
        var scope = Guid.NewGuid();
        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        const long budget = 32L << 20;
        int downloads = 0;
        using var runtime = new OnnxRuntimeService(settings);
        var cache = new RegionSourceCache(runtime.ReleaseRegion);
        RegionReleaseDto last = null!;

        RegionReuseDto Plan(float x) => new(scope, deadline, new RegionSourceDigests(
            RegionSourceDigests.Compute(scope, model), [RegionSourceDigests.Compute(scope, Npy(x)),
                RegionSourceDigests.Compute(scope, weight)]), model.Length, 2 * weight.Length, Guid.NewGuid());

        ExecutionRequestedDto Work(RegionReuseDto plan, string provider = "provider", string? assigned = null,
            Guid? replacement = null, Guid? task = null) =>
            new()
            {
                LeaseId = Guid.NewGuid(), ProviderUserId = provider,
                Subtask = new()
                {
                    TaskId = task ?? Guid.NewGuid(), Id = replacement ?? plan.SourceSubtaskId, DeviceId = device, TaskType = TaskType.Inference,
                    AssignedProviderId = assigned ?? provider, ResourceRequirements = new() { RamBytes = budget },
                    ExecutionSpec = new() { RegionReuse = plan }
                }
            };

        static string Graph(SubtaskDto work) => ArtifactReference.Create(work.TaskId, work.Id,
            TaskUploadFileType.Model, "model", "onnx");
        static string File(SubtaskDto work, string name) => ArtifactReference.Create(work.TaskId, work.Id,
            TaskUploadFileType.Input, name, "npy");

        async Task Run(float x, long reserved = budget)
        {
            var plan = Plan(x);
            var payload = Work(plan);
            last = new(plan.Scope, plan.ExpiresAtUtc, payload.LeaseId, device, payload.ProviderUserId);
            var job = payload.Subtask;
            using var lease = new CancellationTokenSource();
            var call = cache.Open(payload, settings, lease);
            Task<byte[]> Download(string name, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                downloads++;
                if (name == Graph(job)) return Task.FromResult(model.ToArray());
                if (name == File(job, "t0")) return Task.FromResult(Npy(x));
                Check(name == File(job, "t1"), "A transfer crossed task boundaries.");
                return Task.FromResult(weight.ToArray());
            }
            var graph = await call.ModelAsync(Graph(job), Download, lease.Token);
            var input = await call.InputAsync("t0", File(job, "t0"), Download, lease.Token);
            var weights = await call.InputAsync("t1", File(job, "t1"), Download, lease.Token);
            call.VerifyInputs();
            NamedOnnxValue[] feeds = [Feed("t0", new[] { BitConverter.ToSingle(input, header.Length) }, 1, 1),
                Feed("t1", new[] { BitConverter.ToSingle(weights, header.Length) }, 1, 1)];
            var result = await runtime.ExecuteOnnxModelAsync(graph, feeds, lease.Token, job.TaskId,
                allowGpu: false, verifiedHash: SHA256.HashData(graph), memoryBudgetBytes: reserved, region: plan);
            Check(result.Device == "cpu" && ((float[])result.Outputs.Single().Data!).Single() == 3 * x,
                "A previous region result or stale input was used.");
            // Simulate in-place decoding. Retained buffers must be independent.
            Array.Clear(weights);
            Array.Clear(graph);
            call.Complete();
        }

        await Run(2);
        await Run(7);
        Check(downloads == 4 && runtime.InferenceStatistics is { Starts: 1, Reuses: 1, Replacements: 0 },
            "The isolated process, graph or shared weights were transferred twice.");
        await Run(11, budget - 1);
        Check(downloads == 5 && runtime.InferenceStatistics is { Starts: 2, Reuses: 1 },
            "A different exact memory budget reused a compiled region.");
        Console.WriteLine("PASS region MatMul in Windows isolation, two physical tasks, changed input, one graph and weight transfer, exact process budget.");

        scope = Guid.NewGuid();
        await Run(11);
        Check(downloads == 8 && runtime.InferenceStatistics.Starts == 3,
            "A compiled graph, weights or inputs crossed sessions.");
        // Ordinary task ids are client-selected and cannot address a learned region scope.
        await runtime.ExecuteOnnxModelAsync(model, [Feed("t0", new[] { 1f }, 1, 1), Feed("t1", new[] { 2f }, 1, 1)],
            taskId: scope, allowGpu: false, verifiedHash: SHA256.HashData(model), memoryBudgetBytes: budget);
        Check(runtime.InferenceStatistics.Starts == 4, "A legacy task impersonated a region.");
        runtime.ReleaseRegion(scope, deadline);
        Check(runtime.InferenceStatistics.ResidentBytes > 0, "A region release touched a legacy task.");
        runtime.ReleaseCachedSession();
        Console.WriteLine("PASS region session separation, including a colliding legacy task id.");

        using var token = new CancellationTokenSource();
        var plan = Plan(11);
        var request = Work(plan);
        var reader = cache.Open(request, settings, token);
        Task<byte[]> Forbidden(string _, CancellationToken __) => throw new InvalidOperationException("Unexpected transfer.");
        await VerifyOutputRetentionAsync();

        async Task VerifyOutputRetentionAsync()
        {
            var outputs = new RegionSourceCache();
            using var lease = new CancellationTokenSource();
            var source = Work(Plan(2));
            var next = Plan(6) with { PreviousOutputs = new(source.Subtask.TaskId, [new(0, "t2")]) };
            static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
            void Produce()
            {
                var producer = outputs.Open(source, settings, lease);
                var bytes = Npy(6);
                producer.RetainOutput("t2", Hash(bytes), bytes);
                Array.Clear(bytes);
                producer.Complete();
                Check(outputs.RetainedBytes == bytes.Length, "Output retention exceeded one physical file.");
            }

            var big = outputs.Open(source, settings, lease);
            var oversized = new byte[budget / 16 + 1];
            big.RetainOutput("t2", Hash(oversized), oversized);
            big.Complete();
            Check(outputs.RetainedBytes == 0, "A produced tensor exceeded its share of the reserved memory.");
            Produce();
            await Reject<InvalidDataException>(() => Task.FromResult(outputs.Open(
                Work(next, task: source.Subtask.TaskId), settings, lease)));
            await Reject<InvalidDataException>(() => Task.FromResult(outputs.Open(
                Work(next with { ExpiresAtUtc = DateTimeOffset.UtcNow }), settings, lease)));
            var consumer = Work(next);
            var call = outputs.Open(consumer, settings, lease);
            var input = File(consumer.Subtask, "t0");
            await Reject<InvalidDataException>(() => call.InputAsync("t0", input, Forbidden, default,
                (_, _) => throw new InvalidDataException("Storage version changed.")));
            await Reject<OperationCanceledException>(() => call.InputAsync("t0", input, Forbidden, default,
                (_, _) => throw new OperationCanceledException()));
            int authorized = 0;
            var actual = await call.InputAsync("t0", input, Forbidden, default, (name, _) =>
            {
                Check(name == input, "Revalidation used the previous task's credentials.");
                authorized++;
                return Task.CompletedTask;
            });
            Check(authorized == 1 && actual.SequenceEqual(Npy(6)), "Unverified or mutated cached output.");
            call.RetainOutput("t2", Hash(Npy(18)), Npy(18));
            call.Complete();
            Check(outputs.RetainedBytes == 0, "A chain of output references extended retention.");

            Produce();
            var stale = outputs.Open(consumer, settings, lease);
            var permission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = stale.InputAsync("t0", input, Forbidden, default, (_, _) => permission.Task);
            outputs.Clear();
            permission.SetResult();
            await Reject<OperationCanceledException>(() => pending);
            Check(outputs.RetainedBytes == 0, "Authorization repopulated a closed session.");

            foreach (var miss in new[] { "provider", "scope", "task", "name", "authorization" })
            {
                Produce();
                var coldPlan = miss switch
                {
                    "scope" => NewScope(),
                    "task" => next with { PreviousOutputs = new(Guid.NewGuid(), [new(0, "t2")]) },
                    "name" => next with { PreviousOutputs = new(source.Subtask.TaskId, [new(0, "different")]) },
                    _ => next
                };
                var payload = Work(coldPlan, miss == "provider" ? "another" : "provider");
                var reference = File(payload.Subtask, "t0");
                var cold = outputs.Open(payload, settings, lease);
                var reads = 0;
                var result = await cold.InputAsync("t0", reference, (file, _) =>
                {
                    Check(file == reference, "Cold read used a previous task credential.");
                    reads++;
                    return Task.FromResult(Npy(6));
                }, default, miss == "authorization" ? null : (_, _) => throw new InvalidOperationException("Stale hit."));
                cold.Complete();
                Check(reads == 1 && result.SequenceEqual(Npy(6)) && outputs.RetainedBytes == 0,
                    "Cold output did not use exactly one verified input or extended retention.");
            }
            RegionReuseDto NewScope()
            {
                var other = Guid.NewGuid();
                return next with { Scope = other, Sources = new(RegionSourceDigests.Compute(other, model),
                    [RegionSourceDigests.Compute(other, Npy(6)), RegionSourceDigests.Compute(other, weight)]) };
            }
            Produce();
            Check(outputs.Release(new(scope, deadline, source.LeaseId, device, source.ProviderUserId)) &&
                outputs.RetainedBytes == 0, "Close left a produced tensor in memory.");
            Console.WriteLine("PASS region retained output requires a live read grant, exact task, scope and provider, bounded memory and one hop.");
        }

        await Reject<InvalidDataException>(() => reader.ModelAsync(Graph(Work(plan).Subtask), Forbidden, default));
        await Reject<InvalidDataException>(() => reader.InputAsync("t0", File(Work(plan).Subtask, "t0"), Forbidden, default));
        await Reject<InvalidDataException>(() => Task.FromResult(cache.Open(Work(plan, assigned: "other"), settings, token)));
        await Reject<InvalidDataException>(() => Task.Run(reader.VerifyInputs));
        Check((await reader.ModelAsync(Graph(request.Subtask), Forbidden, default)).SequenceEqual(model),
            "Untrusted code modified the retained graph.");
        var retry = Work(plan, replacement: Guid.NewGuid(), task: request.Subtask.TaskId);
        var resumed = cache.Open(retry, settings, token);
        await Reject<InvalidDataException>(() => resumed.ModelAsync(Graph(retry.Subtask), Forbidden, default));
        await Reject<InvalidDataException>(() => resumed.InputAsync("t0", File(retry.Subtask, "t0"), Forbidden, default));
        Check((await resumed.ModelAsync(Graph(request.Subtask), Forbidden, default)).SequenceEqual(model),
            "The authorized original graph was lost when the lease changed.");
        await resumed.InputAsync("t0", File(request.Subtask, "t0"), Forbidden, default);
        await resumed.InputAsync("t1", File(request.Subtask, "t1"), Forbidden, default);
        resumed.VerifyInputs();
        Console.WriteLine("PASS region replacement accepts only the exact original source references.");
        var smaller = Work(plan with { InputBytes = 1 });
        var limited = cache.Open(smaller, settings, token);
        await Reject<InvalidDataException>(() => limited.InputAsync("t0", File(smaller.Subtask, "t0"), Forbidden, default));
        var other = Work(plan, "different");
        var cold = cache.Open(other, settings, token);
        Check(cache.RetainedBytes == 0, "A different provider recovered source bytes.");
        await Reject<InvalidDataException>(() => cold.ModelAsync(Graph(other.Subtask),
            (_, _) => Task.FromResult(new byte[model.Length]), default));
        Check(cache.RetainedBytes == 0, "Incorrect digest populated the cache.");
        Console.WriteLine("PASS region owner, provider, references, missing input, changed bytes and storage size restrictions.");

        var waiting = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = cold.ModelAsync(Graph(other.Subtask), (_, _) => waiting.Task, default);
        var disconnected = new RegionReleaseDto(plan.Scope, plan.ExpiresAtUtc, other.LeaseId, device, other.ProviderUserId);
        Check(cache.Release(disconnected), "A release was not queued while transferring.");
        cache.Clear();
        Check(!cache.Release(disconnected), "A disconnected grant accepted a late notice.");
        waiting.SetResult(model);
        await Reject<OperationCanceledException>(() => pending);
        Check(cache.RetainedBytes == 0, "An obsolete transfer repopulated a cleared session.");
        settings.SharingMemoryBytes = OnnxMemory.Committed(budget, false);
        var noSpace = cache.Open(request, settings, token);
        await noSpace.ModelAsync(Graph(request.Subtask), (_, _) => Task.FromResult(model), default);
        Check(cache.RetainedBytes == 0, "A source exceeded the local sharing limit.");
        long capacity = model.Length + 2 * weight.Length;
        settings.SharingMemoryBytes = OnnxMemory.Committed(budget, false) + capacity;
        for (int i = 0; i < 8; ++i)
        {
            var bounded = Work(Plan(i + 10));
            var call = cache.Open(bounded, settings, token);
            await call.ModelAsync(Graph(bounded.Subtask), i == 0 ? (_, _) => Task.FromResult(model) : Forbidden, default);
            await call.InputAsync("t0", File(bounded.Subtask, "t0"), (_, _) => Task.FromResult(Npy(i + 10)), default);
            await call.InputAsync("t1", File(bounded.Subtask, "t1"), i == 0 ? (_, _) => Task.FromResult(weight) : Forbidden, default);
            call.VerifyInputs();
            call.Complete();
            Check(cache.RetainedBytes == capacity, "A changing input exceeded the exact retention limit.");
        }
        Console.WriteLine("PASS region hot graph and weights retained while changing inputs are evicted at the memory ceiling.");
        settings.SharingMemoryBytes = long.MaxValue;
        settings.SessionIdleSeconds = 0;
        var disabled = cache.Open(request, settings, token);
        await disabled.ModelAsync(Graph(request.Subtask), (_, _) => Task.FromResult(model), default);
        Check(cache.RetainedBytes == 0, "A disabled cache retained a model.");
        settings.SessionIdleSeconds = 30;
        Console.WriteLine("PASS region no repopulation after interruption, zero spare memory and disabled retention.");

        scope = Guid.NewGuid();
        var deferred = Work(Plan(13));
        using var activeLease = new CancellationTokenSource();
        var active = cache.Open(deferred, settings, activeLease);
        var sending = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfer = active.ModelAsync(Graph(deferred.Subtask), (_, _) => sending.Task, activeLease.Token);
        var notice = new RegionReleaseDto(scope, deadline, deferred.LeaseId, device, deferred.ProviderUserId);
        Check(cache.Release(notice) && !cache.Release(notice), "A deferred release was not idempotent.");
        sending.SetResult(model);
        await transfer;
        await active.InputAsync("t0", File(deferred.Subtask, "t0"), (_, _) => Task.FromResult(Npy(13)), activeLease.Token);
        await active.InputAsync("t1", File(deferred.Subtask, "t1"), (_, _) => Task.FromResult(weight), activeLease.Token);
        active.VerifyInputs();
        Check(!activeLease.IsCancellationRequested && cache.RetainedBytes > 0, "Release cancelled the transfer.");
        active.Complete();
        Check(cache.RetainedBytes == 0, "Deferred close left the session in memory.");
        Console.WriteLine("PASS region release preserves active transfers and clears on completion or disconnect.");

        await Run(14);
        var prior = last;
        await Run(15);
        foreach (var stale in new[] { prior, last with { DeviceId = Guid.NewGuid() }, last with { ProviderUserId = "other" },
            last with { Scope = Guid.NewGuid() }, last with { ExpiresAtUtc = deadline.AddSeconds(1) } })
            Check(!cache.Release(stale), "Unrelated or stale close was accepted.");
        Check(cache.RetainedBytes > 0 && runtime.InferenceStatistics.ResidentBytes > 0, "An unrelated release evicted a session.");
        Check(cache.Release(last) && !cache.Release(last) &&
            cache.RetainedBytes == 0 && runtime.InferenceStatistics.ResidentBytes == 0,
            "Authenticated close failed to retire private bytes and native code.");
        Console.WriteLine("PASS region exact account, device, scope, deadline and latest grant retire the idle process once.");

        scope = Guid.NewGuid();
        // Launch of a new AppContainer can outlast the old six-second deadline on
        // shared hosts. Keep the idle timeout beyond the absolute grant deadline.
        settings.SessionIdleSeconds = 90;
        deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        await Run(17);
        Check(cache.RetainedBytes > 0 && runtime.InferenceStatistics.ResidentBytes > 0, "No live session to expire.");
        while (DateTimeOffset.UtcNow < deadline.AddSeconds(5) &&
            (cache.RetainedBytes > 0 || runtime.InferenceStatistics.ResidentBytes > 0)) await Task.Delay(50);
        Check(cache.RetainedBytes == 0 && runtime.InferenceStatistics.ResidentBytes == 0, "Region expired with data retained.");
        await Reject<InvalidDataException>(() => Task.FromResult(cache.Open(Work(Plan(17)), settings, token)));
        Console.WriteLine("PASS region absolute lease expiry erases source buffers and retires the native process.");
    }
}
