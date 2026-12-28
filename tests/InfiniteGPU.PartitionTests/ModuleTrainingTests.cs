using System.Text;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class ModuleTrainingTests
{
    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-gradients")]
    [InlineData("sgd-gradients-v3")]
    public async Task WizardPreparesLegacyTrainingRequestsWithoutTheSamples(string fixture)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, fixture);
        var bundle = await LocalModuleBundle.ReadAsync(["model.py", "request.json"], false,
            (name, _, ct) => File.ReadAllBytesAsync(Path.Combine(root, name), ct),
            default, prepareTraining: true, omitSamples: true);
        Assert.True(bundle.PreparesTraining);
        Assert.Equal(2, bundle.Files.Count);
        Assert.Equal("loss", bundle.Loss);
        Assert.Equal(new[] { "x" }, bundle.DifferentiatedInputs);
        using var request = System.Text.Json.JsonDocument.Parse(bundle.RequestBytes);
        Assert.All(request.RootElement.GetProperty("inputs").EnumerateArray(),
            port => Assert.False(port.TryGetProperty("file", out _)));
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-gradients")]
    [InlineData("sgd-gradients-v3")]
    public async Task OnlyTheReviewedModuleAndDifferentiationCanBecomeASgdDraft(string fixture)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, fixture);
        var selection = new[] { "request.json", "model.py", "x.npy", "target.npy" }
            .Select(name => Path.Combine(root, name)).ToArray();
        Task<LocalModuleBundle> Read(bool prepare, bool dynamic, string? altered = null) =>
            LocalModuleBundle.ReadAsync(selection, dynamic, async (path, _, ct) =>
            {
                var bytes = await File.ReadAllBytesAsync(path, ct);
                if (Path.GetFileName(path) == altered)
                {
                    if (altered == "request.json") return [.. bytes, .. Encoding.UTF8.GetBytes(" ")];
                    bytes[^1] ^= 1;
                }
                return bytes;
            }, default, prepare);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(false, false));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(false, true));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(true, true));
        var approved = await Read(true, false);
        Assert.True(approved.PreparesTraining);
        byte[] Output(string name) => File.ReadAllBytes(Path.Combine(root, "out", name));
        byte[] metadata = Output("manifest.json");
        var (signature, proof) = OnnxTrainingCapture.Verify(Output("model.onnx"), metadata,
            Output("training.onnx"), Output("optimizer.onnx"), Output("initial.ckpt"), approved.SourceSha256, null, default);
        var objective = approved.TrainingObjective(proof);
        Assert.Equal("loss", objective.Kind);
        Assert.Equal(approved.Loss, objective.Output);
        Assert.Equal(["weight"], objective.Parameters);
        Assert.Null(objective.Target);
        Assert.Equal(["x", "target"], signature.Inputs.Select(p => p.Name));
        var other = await Read(true, false, "request.json");
        Assert.NotEqual(approved.Identity(), other.Identity());
        Assert.NotEqual(approved.Identity(), (await Read(true, false, "x.npy")).Identity());
        Assert.Throws<InvalidDataException>(() => other.TrainingObjective(proof));
        Assert.Throws<InvalidDataException>(() => approved.TrainingObjective(proof with
        {
            Source = proof.Source with { Sha256 = new string('a', 64) }
        }));
    }
}
