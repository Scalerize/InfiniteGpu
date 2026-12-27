using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.PartitionTests;

/// <summary>Use the captured reference files through a local-only, range-aware
/// repository. The xUnit tests and multiprocess cluster see the same snapshot.</summary>
internal sealed partial record ProcessorFixture(HubClient Hub, DirectoryInfo Selected,
    JsonElement Spec, InputProcessor Kind, string Revision, bool Generate) : IDisposable
{
    internal const string Model = RepositoryFixture.Repository + "/folder";
    internal const int Limit = 1 << 20;

    internal static async Task<ProcessorFixture> OpenAsync(string root, DirectoryInfo temp, CaptureManifest manifest,
        CancellationToken token)
    {
        var repo = temp.CreateSubdirectory("mock");
        var selected = repo.CreateSubdirectory("folder");
        foreach (string part in new[] { "reference", "processor" })
            foreach (var file in Directory.GetFiles(Path.Combine(root, part)))
                File.Copy(file, Path.Combine(selected.FullName, Path.GetFileName(file)));
        await File.WriteAllTextAsync(Path.Combine(selected.FullName, "tokenization_custom.py"), "pass", token);
        await File.WriteAllTextAsync(Path.Combine(repo.FullName, "tokenizer.json"), "{}", token);
        bool media = File.Exists(Path.Combine(root, "image.bin")) || File.Exists(Path.Combine(root, "audio.wav"));
        using var settings = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "request.json"), token));
        var spec = settings.RootElement.GetProperty("source").GetProperty("processor").Clone();
        var kind = !media ? InputProcessor.Text : spec.TryGetProperty("text", out _) || spec.TryGetProperty("generation", out _) ?
            InputProcessor.TextAndMedia : InputProcessor.Media;
        string revision = manifest.Source.Revision ?? throw new InvalidDataException("A pinned revision is required.");
        var hub = new HubClient(new RepositoryFixture(
            new RepositoryFixture.Snapshot(RepositoryFixture.Repository, revision, repo.FullName)));
        return new(hub, selected, spec, kind, revision, manifest.Capture?.Generation != null);
    }

    internal static NamedOnnxValue[] Inputs(string root, CaptureManifest manifest) =>
        manifest.Inputs.Where(p => !p.Default).Select(p => NumpyTensor.DecodeOwned(p.Name,
            File.ReadAllBytes(Path.Combine(root, p.Name + ".npy")))).ToArray();

    internal Task<CheckpointSnapshot> SnapshotAsync(CancellationToken token) =>
        Hub.SnapshotAsync(Model, Revision, Limit, token, processorKind: Kind, includeGeneration: Generate);

    internal static (byte[] Header, HubGraph Pinned) Bind(CheckpointSnapshot snapshot, byte[] graph,
        byte[] proof, CancellationToken token)
    {
        var header = OnnxCapture.Bind(snapshot, graph, proof, Limit, token);
        return (header, snapshot.BindGraph(header));
    }

    internal async Task<byte[]> MaterializeAsync(DirectoryInfo temp, byte[] header, HubGraph pinned,
        CancellationToken token)
    {
        var path = Path.Combine(temp.FullName, "model.onnx");
        await File.WriteAllBytesAsync(path, header, token);
        var merged = await OnnxPackage.PrepareAsync(Hub, pinned, path, temp.FullName, Limit, token);
        return await File.ReadAllBytesAsync(merged.Path, token);
    }

    public void Dispose() => Hub.Dispose();
}
