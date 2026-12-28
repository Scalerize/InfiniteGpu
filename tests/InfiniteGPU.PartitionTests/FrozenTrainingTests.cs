using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class FrozenTrainingTests(ITestOutputHelper log)
{
    [BridgeParityTests.BridgeTheory]
    [InlineData("frozen-text")]
    [InlineData("frozen-half")]
    [InlineData("frozen-bfloat")]
    [InlineData("frozen-peft")]
    [InlineData("frozen-explicit")]
    [InlineData("frozen-scalar")]
    [InlineData("frozen-module")]
    [InlineData("frozen-module-mse")]
    [InlineData("frozen-tokens")]
    [InlineData("frozen-diffusers")]
    public async Task PrivateStateIsBoundAcrossBothLibraryPassesAndPinnedStages(string sample)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        using var fixture = await FrozenFixture.OpenAsync(root, compile: true);
        var data = fixture.Data;
        var proof = CaptureManifest.Verify(data.ManifestBytes, data.Graph);
        var training = proof.TrainingArtifacts!;
        var frozen = training.Frozen!;
        var inputs = data.Inputs.Concat(data.Targets).ToArray();
        Assert.True(data.UpdateOnly);
        Assert.Equal("float32", frozen.ComputeDtype);
        Assert.NotEmpty(frozen.Ports);
        Assert.Equal(frozen.Ports.Length, proof.ExternalWeights!.Length);
        Assert.DoesNotContain(data.Inputs.Concat(data.Targets), p => FrozenWeightPorts.IsPrivate(p.Name));
        Assert.All(frozen.Ports, p => Assert.True(FrozenWeightPorts.IsPrivate(p.Name)));
        Assert.Equal(4, data.Reference.Length);
        Assert.Equal(fixture.Values, await File.ReadAllBytesAsync(Path.Combine(root, "trainable.safetensors")));
        Assert.Equal(data.Descriptor.ProgramSha256, fixture.Package.Digest);
        var round = TrainingShardPlanner.FirstRound(4, 1, TrainingShardPlanner.SynchronousSgd, 0, Guid.NewGuid()) with
        {
            ExpectedSourceSha256 = data.Descriptor.CheckpointSha256,
            BaseCheckpoint = new("initial", data.Descriptor.CheckpointSha256, data.Initial.Length)
        };
        var program = fixture.Program(round, data.Initial);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.Parameters.SelectMany(p => p.Values).ToArray().AsSpan()))),
            program.ParameterSha256);
        var terminal = new CapturedSgdProgram(data.Descriptor, round, data.ManifestBytes, data.Graph, data.Initial, default);
        Assert.Equal(program.ParameterSha256, terminal.ParameterSha256);
        Assert.Throws<InvalidOperationException>(() => terminal.Freeze());
        RejectMutation(fixture, proof, round);

        var limits = new OnnxCompilationDto(FrozenFixture.Limit, 16, fixture.Package, 4L * FrozenFixture.Limit);
        var stages = Compiler.CompileSource(program.Freeze(), inputs, 0, null, 2, default, 1,
            [new(64 << 20, 1L << 30)], limits, fixture.Index.Files, gradients: data.Descriptor).ToArray();
        Assert.Equal(2, stages.Length);
        var live = inputs.ToDictionary(x => x.Name, StringComparer.Ordinal);
        long bytes = 0;
        Dictionary<string, NamedOnnxValue>? result = null;
        foreach (var stage in stages)
        {
            var graph = await PinnedOnnxPackage.ExpandAsync(fixture.Hub,
                limits with { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default, n => bytes += n);
            var feeds = stage.InputNames.Select(name => live[name]).ToArray();
            new ExecutionAdmission(graph, stage.EstimatedMemoryBytes, FrozenFixture.Limit, default).Verify(feeds, default);
            result = Inference.Run(graph, feeds);
            foreach (var (name, value) in result) live[name] = value;
        }
        Assert.NotNull(result);
        var reference = data.Reference[0];
        Assert.InRange(Math.Abs(result[data.Loss].AsTensor<float>().Single() - reference.Loss), 0, 2e-5);
        var predicted = data.Parameters.SelectMany(p => result[p.Gradient].AsTensor<float>().ToArray()).ToArray();
        Assert.Equal(reference.Gradients.Length, predicted.Length);
        var maximum = reference.Gradients.Zip(predicted, (a, b) => MathF.Abs(a - b)).Max();
        Assert.InRange(maximum, 0, 2e-5f);
        Assert.InRange(bytes, 1, 2 * fixture.Package.WeightBytes);
        log.WriteLine($"{sample}, {bytes} B on stages, {fixture.Values.Length} B selected, max gradient error {maximum:E4}.");
    }

    private static void RejectMutation(FrozenFixture fixture, CaptureManifest proof, TrainingRoundDto round)
    {
        var data = fixture.Data;
        var package = fixture.Package;
        var forged = data.Descriptor with { Weights = package with { Revision = new string('1', 40) } };
        Assert.Throws<InvalidDataException>(() =>
            new CapturedSgdProgram(forged, round, data.ManifestBytes, data.Graph, data.Initial, default));
        Assert.Throws<InvalidDataException>(() => OnnxTrainingCapture.Verify(data.Graph, data.ManifestBytes, data.Training,
            data.Optimizer, data.Initial, proof.Source.Sha256, null, default));
        var training = ModelProto.Parser.ParseFrom(data.Training);
        var privateInput = training.Graph.Input.First(i => FrozenWeightPorts.IsPrivate(i.Name));
        string name = privateInput.Name;
        privateInput.Name = "client_input";
        Assert.Throws<InvalidDataException>(() => FrozenDerivative.VerifyOptimizer(proof, training));
        privateInput.Name = name;
        training.MetadataProps.Single(p => p.Key == FrozenWeightPorts.SourceKey).Value = new string('3', 64);
        Assert.Throws<InvalidDataException>(() => FrozenDerivative.VerifyOptimizer(proof, training));
        var altered = fixture.Values.ToArray();
        altered[^1] ^= 0x40;
        var path = Path.Combine(fixture.Root, "out");
        var graph = File.ReadAllBytes(Path.Combine(path, "model.onnx"));
        var manifest = File.ReadAllBytes(Path.Combine(path, "manifest.json"));
        Assert.Throws<InvalidDataException>(() => FrozenDerivative.Bind(fixture.Snapshot, fixture.Selection, altered,
            graph, manifest, FrozenFixture.Limit, default));
        var parameters = fixture.Selection.Parameters.ToArray();
        parameters[0] = parameters[0] with { Name = "wrong" };
        Assert.Throws<InvalidDataException>(() => FrozenDerivative.Bind(fixture.Snapshot,
            fixture.Selection with { Parameters = parameters }, fixture.Values, graph, manifest, FrozenFixture.Limit, default));
    }
}
