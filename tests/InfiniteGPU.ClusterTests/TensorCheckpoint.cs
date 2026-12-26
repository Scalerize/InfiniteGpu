using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.ClusterTests;

/// <summary>Deterministic single-file decoder shared by the process and HTTP integration tests.</summary>
internal sealed class TensorCheckpoint : IDisposable
{
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<string>> ExecutionSpec =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.Subtasks.AsNoTracking().Where(s => s.TaskId == id && s.Cooperative && s.ShardIndex == 0)
                .Select(s => s.ExecutionSpecJson).Single());

    // Include replaced attempts when checking that a retry released its entire predecessor group.
    internal static readonly Func<AppDbContext, Guid, CancellationToken, Task<int>> ReleasedLeases =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.ExecutionLeases.IgnoreQueryFilters()
                .Count(l => l.Subtask.TaskId == id && l.Subtask.Cooperative && l.ReleasedAtUtc != null));

    private readonly DirectoryInfo _root = System.IO.Directory.CreateTempSubdirectory("InfiniteGPU-TensorCheckpoint-");
    internal string Directory => _root.FullName;
    internal long ModelBytes { get; }

    internal TensorCheckpoint(int layers, int heads = 4)
    {
        var model = new TransformerShape(layers, 64, 192, heads, heads / 2, 64 / heads, 128, 256, false, false, 10000, 1e-5);
        Write("config.json", new
        {
            model_type = "llama", num_hidden_layers = model.Layers, hidden_size = model.Width,
            intermediate_size = model.Expansion, num_attention_heads = model.Heads, num_key_value_heads = model.KeyValueHeads,
            vocab_size = model.Vocabulary, max_position_embeddings = 256, rms_norm_eps = model.Epsilon,
            torch_dtype = "float32", tie_word_embeddings = false
        });
        var vocabulary = Enumerable.Range(0, model.Vocabulary).ToDictionary(i => i == 0 ? "[UNK]" : $"v{i}", i => i);
        Write("tokenizer.json", new
        {
            version = "1.0", pre_tokenizer = new { type = "Whitespace" },
            model = new { type = "WordLevel", unk_token = "[UNK]", vocab = vocabulary }
        });
        const string file = "model.safetensors";
        var weights = WeightLayout.ForStage(model, new(0, model.Layers), false)
            .Select(t => new WeightSlice(t.Name, file, 0, t.Elements * 4, "F32", t.Dimensions)).ToArray();
        using var output = File.Create(Path.Combine(Directory, file));
        output.Write(HubClient.CompactHeader(weights));
        var random = new Random(27381);
        foreach (var weight in weights)
        {
            var data = new float[weight.Length / 4];
            for (int i = 0; i < data.Length; ++i)
                data[i] = (weight.Dimensions.Length == 1 ? 1f : 0f) + .25f * (random.NextSingle() - .5f);
            output.Write(MemoryMarshal.AsBytes(data.AsSpan()));
        }
        ModelBytes = weights.Sum(weight => weight.Length);

        void Write<T>(string name, T value) => File.WriteAllBytes(Path.Combine(Directory, name),
            JsonSerializer.SerializeToUtf8Bytes(value));
    }

    internal static async Task<ClusterJob> AssignmentAsync(AppDbContext db, Guid id, CancellationToken ct)
    {
        var json = await ExecutionSpec(db, id, ct);
        using var spec = JsonDocument.Parse(json);
        var job = spec.RootElement.GetProperty("job").Deserialize<ClusterJob>(JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("A native assignment is missing.");
        job.ValidatePurpose();
        if (job.TensorParallel) TensorSlice.ValidateGroup(job.Model.Config.Shape, job.Workload, job.Layers);
        return job;
    }

    public void Dispose() => _root.Delete(true);
}
