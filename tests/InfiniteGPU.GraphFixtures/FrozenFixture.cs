using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.TrainingTests;

namespace InfiniteGPU.PartitionTests;

/// <summary>Bind the same isolated two-pass exports for compiler parity and cluster tests.</summary>
internal sealed class FrozenFixture : IDisposable
{
    internal const int Limit = 16 << 20;
    private const string Base = "offline-tests/tiny-bert";
    internal const string Adapter = "offline-tests/tiny-bert-rslora";
    private static readonly string AdapterRevision = new('5', 40);

    internal required SgdFixture Data { get; init; }
    internal required HubClient Hub { get; init; }
    internal required PinnedOnnxPackage.Index Index { get; init; }
    internal required CheckpointSnapshot Snapshot { get; init; }
    internal required TrainingSelection Selection { get; init; }
    internal required byte[] Values { get; init; }
    internal required string Root { get; init; }
    internal OnnxPackageDto Package => Data.Descriptor.Weights!;

    private static string Revision(string root)
    {
        using var request = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "request.json")));
        return request.RootElement.GetProperty("source").GetProperty("revision").GetString()!;
    }

    internal static HubClient CreateHub(string root, Func<HttpMessageHandler, HttpMessageHandler>? inspect = null)
    {
        var snapshots = new List<RepositoryFixture.Snapshot> { new(Base, Revision(root), Path.Combine(root, "reference")) };
        string directory = Path.Combine(root, "reference-adapter");
        if (Directory.Exists(directory)) snapshots.Add(new(Adapter, AdapterRevision, directory));
        var fixture = new RepositoryFixture(snapshots[0], snapshots.Skip(1).ToArray());
        return new HubClient(inspect?.Invoke(fixture) ?? fixture);
    }

    internal static async Task<FrozenFixture> OpenAsync(string root, CancellationToken token = default, bool compile = false)
    {
        var hub = CreateHub(root);
        try
        {
            string revision = Revision(root);
            string output = Path.Combine(root, "out");
            using var request = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "request.json")));
            var source = request.RootElement.GetProperty("source");
            var snapshot = source.GetProperty("kind").GetString() switch
            {
                "module" => await hub.SnapshotForModuleAsync(Base, revision, "state.safetensors",
                    await File.ReadAllBytesAsync(Path.Combine(root, "author", "model.py"), token), Limit, token),
                "diffusers" => await hub.SnapshotAsync(Base + "/" + source.GetProperty("component").GetString(),
                    revision, Limit, token, includeLibraryIndex: true),
                _ when source.TryGetProperty("adapters", out var adapters) =>
                    await hub.SnapshotWithAdapterAsync(Adapter, AdapterRevision, $"{Base}@{revision}",
                        adapters[0].GetProperty("scale").GetDouble(), Limit, token),
                _ => await hub.SnapshotAsync(Base, revision, Limit, token)
            };
            var selection = JsonSerializer.Deserialize<TrainingSelection>(
                await File.ReadAllBytesAsync(Path.Combine(root, "selection.json"), token), JsonSerializerOptions.Web)!;
            var values = await hub.ReadTrainableAsync(snapshot, selection, Limit, token);
            var graph = await File.ReadAllBytesAsync(Path.Combine(output, "model.onnx"), token);
            var proof = await File.ReadAllBytesAsync(Path.Combine(output, "manifest.json"), token);
            // Lower while locations are still the validated capture aliases. The portable
            // derivative is then bound to immutable Hub files independently of the optimizer.
            var generated = compile ? SgdCompiler.Compile(graph, proof, Limit, token) : null;
            var derivative = FrozenDerivative.Bind(snapshot, selection, values, graph,
                generated?.Attach(proof) ?? proof, Limit, token);
            using var stream = new MemoryStream(derivative.Graph, writable: false);
            var package = await PinnedOnnxPackage.InspectAsync(hub, snapshot.BindGraph(derivative.Graph),
                stream, Limit, Limit, token) ?? throw new InvalidDataException("Expected a pinned derivative.");
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, derivative.Graph, token);
            var data = new SgdFixture(root, derivative.Graph, derivative.Manifest, package, generated: generated);
            OnnxTrainingCapture.Verify(data.Graph, data.ManifestBytes, data.Training, data.Optimizer,
                data.Initial, snapshot.Fingerprint(), null, token, package);
            return new()
            {
                Root = root, Hub = hub, Data = data, Index = index, Snapshot = snapshot, Selection = selection, Values = values
            };
        }
        catch
        {
            hub.Dispose();
            throw;
        }
    }

    internal CapturedSgdProgram Program(TrainingRoundDto round, byte[] source, CancellationToken token = default) =>
        new(Data.Descriptor, round, Data.ManifestBytes, Data.Graph, source, token, Index.Graph) { PinnedFiles = Index.Files };

    internal async Task SaveAsync(string path, CancellationToken token = default)
    {
        Directory.CreateDirectory(path);
        await WriteAsync("model.onnx", Data.Graph);
        await WriteAsync("manifest.json", Data.ManifestBytes);
        await WriteAsync("package.json", JsonSerializer.SerializeToUtf8Bytes(Package, JsonSerializerOptions.Web));

        async Task WriteAsync(string name, byte[] bytes)
        {
            await using var stream = new FileStream(Path.Combine(path, name), FileMode.CreateNew, FileAccess.Write);
            await stream.WriteAsync(bytes, token);
        }
    }

    public void Dispose() => Hub.Dispose();
}
