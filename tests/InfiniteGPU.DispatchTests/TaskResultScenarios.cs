using System.Text.Json;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string ResultsTag = "TaskResults.CompletedOutputs";

    public async Task TaskResultsAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        var query = new TaskResultQuery(new TaskResultStore(db));
        var one = ResultJobs(1);
        var only = one.Subtasks.Single();
        const string text = "  Ligne 1\nLigne 2 😄\r\n";
        const string json = """{ "value": 9007199254740993, "more": [true, null] }""";
        ReportResults(only, FileOutput(only, "picture", "png"), FileOutput(only, "geometry", "ply"),
            new { tensorName = "caption", payloadType = "Text", payload = text },
            new { tensorName = "values", payloadType = "Json", payload = json },
            new { tensorName = "numbers", payloadType = "Json", payload = new[] { 4, 8 } });
        var running = ResultJobs(1);
        running.Status = TaskState.InProgress;
        var audio = PassageResults();
        var many = ResultJobs(129);
        foreach (var row in many.Subtasks.Reverse())
        {
            row.Pipeline = true;
            ReportResults(row, FileOutput(row, "picture", "png"));
            many.Items.Add(new() { Position = row.ShardIndex, ResultSubtaskId = row.Id });
        }
        var language = ResultJobs(2);
        var leader = language.Subtasks.First();
        foreach (var row in language.Subtasks) row.Cooperative = true;
        foreach (int i in new[] { 0, 1 }) language.Items.Add(new() { Position = i, ResultSubtaskId = leader.Id });
        ReportResults(leader, new { tensorName = "stage", payloadType = "Json", payload = "{}" },
            new { tensorName = "texts", payloadType = "Json", payload = """["first","second"]""" });
        var checkpoint = CheckpointResults();
        var batches = OrderedResults();
        var examples = ProjectedExamples(65);
        var generation = GeneratedTextResults();
        db.Tasks.AddRange(one, running, audio, many, language, checkpoint, batches, examples, generation);
        await SaveAsync(db);

        async Task<TaskResultFileDto[]> Read(Entity.Task task, string owner = Requester, bool inspect = false)
        {
            database.Sql.Reset();
            if (inspect) database.Sql.CaptureSelectTag = ResultsTag;
            var files = await query.ReadAsync(owner, task.Id, _ct);
            var sql = database.Sql.Statements.Single();
            Require(sql.StartsWith("-- " + ResultsTag, StringComparison.Ordinal) && sql.Contains("SELECT") &&
                sql.Contains("[ResultData]") && !sql.Contains("[Params]") && !sql.Contains("[ExecutionSpecJson]"));
            if (inspect) await database.Sql.InspectPlanAsync($"Task results ({task.Subtasks.Count} steps)", db, _ct);
            return files;
        }

        var files = await Read(one, inspect: true);
        Require(files.Length == 5 && files[0].FileUrl == ResultAddress(only, "picture", "png") &&
            files[1].FileUrl == ResultAddress(only, "geometry", "ply"));
        Require(files[2] is { Format: "txt", Payload: text } && files[3] is { Format: "json", Payload: json } &&
            files[4] is { Format: "json", Payload: "[4,8]" });
        Require((await Read(one, Other)).Length == 0 && (await Read(running)).Length == 0);
        Require(await Read(language) is [{ Format: "json", Name: "texts", Payload: """["first","second"]""" }]);
        var joined = (await Read(audio)).Single();
        Require(joined.FileUrl == ResultAddress(audio.Subtasks.Last(), "audio", "wav") && joined.NumpyParts == null);
        var pictures = await Read(many, inspect: true);
        Require(pictures.Length == many.Subtasks.Count);
        foreach (var row in many.Subtasks)
        {
            var file = pictures[row.ShardIndex];
            Require(file.Name == $"item-{row.ShardIndex + 1}-picture" && file.FileUrl == ResultAddress(row, "picture", "png"));
        }
        var saved = (await Read(checkpoint)).Single();
        Require(saved.Sha256 == ResultDigest(2) && saved.FileUrl == ArtifactReference.Create(checkpoint.Id,
            checkpoint.Subtasks.Last().Id, TaskUploadFileType.CheckpointShard, "aggregate", "ckpt"));
        CheckOrderedResults(await Read(batches), batches);
        var projections = await Read(examples, inspect: true);
        Require(projections.Length == 65);
        foreach (var row in examples.Subtasks.Where(s => s.ExecutionStage is { IsTerminal: true }))
            Require(projections[row.ShardIndex].FileUrl == ResultAddress(row, "prediction", "npy") &&
                projections[row.ShardIndex].NumpyParts == null);
        var generated = await Read(generation, inspect: true);
        Require(generated.Length == 4 && (await Read(generation, Other)).Length == 0);
        foreach (var i in new[] { 1, 2 })
        {
            var tokens = generated.Single(f => f.Name == $"item-{i}-generated_ids");
            Require(tokens.TextDecoder is { Repository: "lab/text", Decoder.MaxNewTokens: 4 } pin &&
                pin.Revision == new string('a', 40) && pin.Digest == ResultDigest(3) &&
                pin.File == $"folder/capture-{pin.Digest}.onnx" && pin.Decoder.ConfigSha256 == ResultDigest(2));
            Require(generated.Single(f => f.Name == $"item-{i}-generated_length").TextDecoder == null);
        }
        await OnnxCompilerPlacementAsync(db);
        await InvalidResultsAsync(db, query);
        Console.WriteLine("PASS task results, 1 SELECT for 1, 15 and 129 steps, final WAV, inline payloads, ownership, " +
            "shared leader, checkpoint, pinned generated text and ordered ONNX microbatches.");
    }

    private Entity.Task GeneratedTextResults()
    {
        var task = ProjectedExamples(2);
        var package = new OnnxPackageDto("lab/text", new string('a', 40), $"folder/capture-{ResultDigest(3)}.onnx",
            128, ResultDigest(3), 4096)
        {
            Captured = true, TextDecoder = new("Tokenizer", ResultDigest(1), ResultDigest(2), 24, 4)
        };
        string Spec(bool terminal) => JsonSerializer.Serialize(new
        {
            partition = new { isTerminal = terminal }, runMode = "inference",
            compilation = new OnnxCompilationDto(4096, 1, package)
        }, JsonSerializerOptions.Web);
        foreach (var row in task.Subtasks.Where(s => s.ExecutionStage is { IsTerminal: true }))
        {
            row.ExecutionSpecJson = Spec(true);
            ReportResults(row,
                new { tensorName = "generated_ids", payloadType = "Json",
                    payload = new { dtype = "int64", shape = new[] { 1, 4 }, data = new[] { 4, 5, 2, 0 } } },
                new { tensorName = "generated_length", payloadType = "Json",
                    payload = new { dtype = "int64", shape = new[] { 1 }, data = new[] { 3 } } });
            var raw = row.ResultsJson!;
            Require(ResultVocabulary.Bind(raw, Spec(false)) == raw && ResultVocabulary.Bind(raw, "{}") == raw);
            row.ResultsJson = ResultVocabulary.Bind(raw, row.ExecutionSpecJson);
            Require(row.ResultsJson != raw && row.ResultsJson == ResultVocabulary.Bind(raw, Spec(true)));
        }
        return task;
    }

    private Entity.Task ProjectedExamples(int count)
    {
        var task = ResultJobs(2 * count);
        var rows = task.Subtasks.ToArray();
        for (int i = 0; i < count; i++)
        {
            var compiler = rows[i];
            var result = rows[rows.Length - i - 1];
            var stage = ResultPlan(task, 1, 1).Single();
            result.ExecutionStage = stage;
            result.ShardIndex = compiler.ShardIndex = i;
            result.ShardCount = compiler.ShardCount = count;
            task.Items.Add(new() { Position = i, ResultSubtaskId = compiler.Id });
            ReportResults(result, FileOutput(result, "prediction", "npy"));
        }
        return task;
    }

    private Entity.Task ResultJobs(int count, TaskType type = TaskType.Inference)
    {
        var task = Jobs(count, type: type);
        task.Status = TaskState.Completed;
        task.CompletedAt = Now;
        foreach (var row in task.Subtasks)
        {
            row.Status = SubtaskStatus.Completed;
            row.CompletedAt = Now;
        }
        return task;
    }

    private static void ReportResults(Subtask row, params object[] outputs) =>
        row.ResultsJson = JsonSerializer.Serialize(new { outputs }, JsonSerializerOptions.Web);

    private static string ResultAddress(Subtask row, string name, string extension) =>
        ArtifactReference.Create(row.TaskId, row.Id, TaskUploadFileType.Output, name, extension);

    private static string ResultDigest(int index) => index.ToString("x64");

    private static object FileOutput(Subtask row, string name, string extension) => new
    {
        tensorName = name, payloadType = "Binary", fileUrl = ResultAddress(row, name, extension),
        format = extension, sha256 = ResultDigest(row.ShardIndex)
    };

    private static Entity.ExecutionStage[] ResultPlan(Entity.Task task, int stages, int batches)
    {
        var plan = new Entity.ExecutionPlan { Task = task, Status = ExecutionPlanStatus.Completed, MicroBatchCount = batches };
        task.ExecutionPlans.Add(plan);
        for (int i = 0; i < stages; i++)
            plan.Stages.Add(new() { ExecutionPlan = plan, Index = i, IsTerminal = i + 1 == stages });
        return plan.Stages.ToArray();
    }

    private Entity.Task PassageResults()
    {
        var task = ResultJobs(15);
        var stages = ResultPlan(task, 3, 7);
        foreach (var row in task.Subtasks)
        {
            int stage = row.ShardIndex / 7;
            row.Pipeline = true;
            row.ExecutionStage = stages[stage];
            row.ShardIndex %= 7;
            row.ShardCount = stage == 2 ? 1 : 7;
            ReportResults(row, stage == 0 ? FileOutput(row, "activation", "igpa") : FileOutput(row, "audio", "wav"));
        }
        task.Items.Add(new() { Position = 0, ResultSubtaskId = task.Subtasks.Last().Id });
        return task;
    }

    private Entity.Task OrderedResults()
    {
        var task = ResultJobs(5);
        var stages = ResultPlan(task, 2, 3);
        var rows = task.Subtasks.ToArray();
        rows[0].ExecutionStage = stages[0];
        ReportResults(rows[0], FileOutput(rows[0], "transfer", "igt"));
        rows[1].ReplacedById = rows[2].Id;
        rows[1].ExecutionStage = stages[1];
        rows[1].ShardIndex = 2;
        for (int i = 2; i < rows.Length; i++)
        {
            var row = rows[i];
            row.ExecutionStage = stages[1];
            row.ShardIndex = rows.Length - i - 1;
            row.ShardCount = 3;
            object[] outputs = [FileOutput(row, "values", "npy"), FileOutput(row, "preview", "png")];
            if (row.ShardIndex == 1) Array.Reverse(outputs);
            ReportResults(row, outputs);
        }
        return task;
    }

    private static void CheckOrderedResults(TaskResultFileDto[] files, Entity.Task task)
    {
        Require(files.Length == 4 && files[0] is { Name: "values", Format: "npy", FileUrl: null, Generated: false });
        var parts = Present(files[0].NumpyParts);
        Require(parts.Length == 3);
        foreach (var row in task.Subtasks.Skip(2))
        {
            int i = row.ShardIndex;
            Require(parts[i].Reference == ResultAddress(row, "values", "npy") && parts[i].Sha256 == ResultDigest(i));
            Require(files[i + 1].Name == $"item-{i + 1}-preview" && files[i + 1].FileUrl == ResultAddress(row, "preview", "png"));
        }
    }

    private Entity.Task CheckpointResults()
    {
        var task = ResultJobs(3, TaskType.Train);
        foreach (var row in task.Subtasks.Skip(1))
        {
            int version = row.ShardIndex;
            row.ShardIndex = -1;
            row.CompletedAt = Now.AddMinutes(version - 3);
            var digest = ResultDigest(version);
            var training = new TrainingCheckpointReportDto
            {
                ShardIndex = -1, RoundIndex = version, SampleCount = 2, TotalSampleCount = 2,
                BatchCount = 1, OptimizerSteps = 1, MeanLoss = 0.1, CheckpointBytes = 512,
                SourceSha256 = digest, GraphSha256 = digest, WorkloadSha256 = digest, CheckpointSha256 = digest
            };
            ReportResults(row, new
            {
                tensorName = "updated_weights", payloadType = "Binary", training,
                fileUrl = ArtifactReference.Create(task.Id, row.Id, TaskUploadFileType.CheckpointShard, "aggregate", "ckpt")
            });
        }
        return task;
    }

    private async Task InvalidResultsAsync(AppDbContext db, TaskResultQuery query)
    {
        var missing = OrderedResults();
        missing.Subtasks.Last().Status = SubtaskStatus.Pending;
        var invalid = new List<Entity.Task> { missing };
        var broken = PassageResults();
        broken.Items.Add(new() { Position = 1, ResultSubtaskId = Guid.NewGuid() });
        invalid.Add(broken);
        foreach (string error in new[] { "owner", "work", "type", "tensor", "hash", "duplicate", "changed", "activation" })
        {
            var task = OrderedResults();
            var work = task.Subtasks.ElementAt(3);
            var reference = ArtifactReference.Create(error == "owner" ? Guid.NewGuid() : task.Id,
                error == "work" ? task.Subtasks.Last().Id : work.Id,
                error == "type" ? TaskUploadFileType.Input : TaskUploadFileType.Output,
                error == "tensor" ? "another" : "values", error == "activation" ? "igpa" : "npy");
            var output = new
            {
                tensorName = "values", payloadType = "Binary", fileUrl = reference,
                sha256 = error == "hash" ? null : ResultDigest(work.ShardIndex)
            };
            ReportResults(work, output, error == "duplicate" ? output : FileOutput(work, "preview", error == "changed" ? "npy" : "png"));
            invalid.Add(task);
        }
        db.Tasks.AddRange(invalid);
        await SaveAsync(db);
        foreach (var task in invalid)
        {
            database.Sql.Reset();
            await ThrowsAsync<InvalidDataException>(() => query.ReadAsync(Requester, task.Id, _ct));
            Require(database.Sql.Statements.Length == 1);
        }
    }
}
