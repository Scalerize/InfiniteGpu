using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.TrainingTests;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class SgdMicroBatchTests(ITestOutputHelper log)
{
    private static readonly StageCapacityDto[] Pcs =
        [new(64 << 20, 1L << 30), new(48 << 20, 1L << 30), new(32 << 20, 1L << 30)];
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static SgdFixture Fixture(string sample) =>
        new(Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample));

    private static TrainingRoundDto Round(SgdFixture data, int epochs) =>
        TrainingShardPlanner.FirstRound(epochs, 1, TrainingShardPlanner.SynchronousSgd, 0, Guid.NewGuid()) with
        {
            ExpectedSamples = 4,
            ExpectedSourceSha256 = data.Descriptor.CheckpointSha256,
            ExpectedWorkloadSha256 = new string('A', 64),
            BaseCheckpoint = new("checkpoint", data.Descriptor.CheckpointSha256, data.Initial.Length)
        };

    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-gradients")]
    [InlineData("sgd-auto-vision")]
    public void StagedTrainingPreservesTheDeclaredInputBounds(string sample)
    {
        var data = Fixture(sample);
        var original = Digest(data.Graph);
        var program = new CapturedSgdProgram(data.Descriptor, Round(data, 1),
            data.ManifestBytes, data.Graph, data.Initial, default);
        var model = ModelProto.Parser.ParseFrom(program.Freeze());
        Assert.Equal(original, Digest(data.Graph));
        Assert.Contains(model.MetadataProps, entry => entry.Key == OnnxConstraints.Key);
        OnnxConstraints.CheckDimensions(model, new() { ["batch"] = 1 });
        var range = program.Manifest.Dimensions["batch"];
        Assert.Throws<ArgumentException>(() =>
            OnnxConstraints.CheckDimensions(model, new() { ["batch"] = range.Max + 1 }));
        OnnxConstraints.Attach(model, program.Manifest, alreadyBound: true);
        model.MetadataProps.Single(p => p.Key == OnnxConstraints.Key).Value = "{}";
        Assert.Throws<InvalidDataException>(() => OnnxConstraints.Attach(model, program.Manifest, alreadyBound: true));
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-shared")]
    [InlineData("sgd-shared-scalar")]
    [InlineData("sgd-ordered")]
    [InlineData("paired-onnx")]
    [InlineData("paired-transformers")]
    [InlineData("sgd-onnx-classification-v3")]
    [InlineData("sgd-onnx-gradients-v3")]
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
    public async Task UnevenMicrobatchesCommitOnceAndResumeAfterRepartition(string sample)
    {
        using var frozen = sample.StartsWith("frozen-", StringComparison.Ordinal)
            ? await FrozenFixture.OpenAsync(Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample))
            : null;
        await CheckRepartitionAsync(frozen?.Data ?? Fixture(sample), frozen, sample);
    }

    private async Task CheckRepartitionAsync(SgdFixture data, FrozenFixture? frozen, string sample)
    {
        var limits = frozen == null ? null : new OnnxCompilationDto(FrozenFixture.Limit, 16, frozen.Package,
            4L * FrozenFixture.Limit);
        int epochs = data.Reference.Length == 0 ? 1 : data.Reference.Length;
        var round = Round(data, epochs);
        var source = data.Initial;
        var feeds = data.Inputs.Concat(data.Targets).ToArray();
        double maximum = 0;
        for (int step = 0; step < epochs; step++)
        {
            bool tensor = step is 1 or 3;
            int width = step switch { 0 when epochs > 1 => 1, 2 => 3, _ => 2 };
            int batches = step == 2 ? 2 : 3;
            var spec = data.Descriptor with { TensorParallel = tensor };
            var program = frozen?.Program(round, source) ??
                new CapturedSgdProgram(spec, round, data.ManifestBytes, data.Graph, source, default);
            var baseline = program.Freeze();
            var plan = Compiler.CompileSource(baseline, feeds, 0, null, width, default,
                batches, Pcs, limits, program.PinnedFiles, tensorParallel: tensor, canReplicateInputs: true,
                gradients: spec).ToArray();
            if (frozen != null)
            {
                var whole = Assert.Single(Compiler.CompileSource(baseline, feeds, 0, null, 1, default,
                    1, Pcs, limits, program.PinnedFiles, gradients: spec));
                baseline = await PinnedOnnxPackage.ExpandAsync(frozen.Hub,
                    limits! with { MaxStageModelBytes = whole.MaterializedBytes }, whole.ModelBytes, default);
                long received = 0;
                for (int i = 0; i < plan.Length; i++)
                {
                    var stage = plan[i];
                    byte[] graph = await PinnedOnnxPackage.ExpandAsync(frozen.Hub,
                        limits! with { MaxStageModelBytes = stage.MaterializedBytes },
                        stage.ModelBytes, default, n => received += n);
                    plan[i] = stage with { ModelBytes = graph };
                }
                Assert.InRange(received, 1L, plan.Sum(stage => stage.MaterializedBytes));
                log.WriteLine($"{sample}, epoch={step}, hydrated={received}, checkpoint={source.Length}.");
            }
            if (tensor) Assert.Contains(plan, stage => stage.PredecessorIndices.Count >= width);
            else Assert.Equal(width, plan.Length);
            var expected = feeds.Select(v => v.Name).Except(program.SharedInputs).Order(StringComparer.Ordinal).ToArray();
            Assert.All(plan, stage =>
            {
                Assert.Equal(batches, stage.MicroBatchCount);
                if (program.SharedInputs.Count == 0) Assert.Null(stage.SliceInputNames);
                else Assert.Equal(expected, stage.SliceInputNames);
            });

            var merged = await MergeAsync(spec, round, baseline, feeds, plan);
            var (loss, gradients) = program.ReadOutputs(merged);
            var expectedLoss = data.Reference.Length > 0 ? data.Reference[step].Loss : data.Expected[data.Loss].Single();
            maximum = Math.Max(maximum, Math.Abs(loss - expectedLoss));
            var values = new List<float>();
            foreach (var (name, _, grad) in gradients)
            {
                var parameter = data.Parameters.Single(p => p.Name == name);
                for (int i = 0; i < grad.Length; i++)
                {
                    float expectedGradient = data.Reference.Length > 0
                        ? data.Reference[step].Gradients[values.Count] : data.Expected[parameter.Gradient][i];
                    maximum = Math.Max(maximum, Math.Abs(grad[i] - expectedGradient));
                    parameter.Values[i] -= .02f * grad[i];
                    if (data.Reference.Length > 0)
                        maximum = Math.Max(maximum, Math.Abs(parameter.Values[i] - data.Reference[step].After[values.Count]));
                    values.Add(parameter.Values[i]);
                }
            }
            Assert.InRange(maximum, 0, 2e-5);
            log.WriteLine($"{sample}, epoch={step}, batches={batches}, stages={plan.Length}, tensor={tensor}, " +
                $"loss={loss:G8}, peak={plan.Max(p => p.EstimatedMemoryBytes)}, max error={maximum:G6}.");
            if (round.IsFinal) break;
            source = new byte[TrainingCheckpointEncoding.HeaderBytes + values.Count * sizeof(float)];
            Assert.Equal(data.Parameters.Sum(p => p.Values.Length) * sizeof(float),
                source.Length - TrainingCheckpointEncoding.HeaderBytes);
            TrainingParameterHeader.Write(source.AsSpan(0, TrainingCheckpointEncoding.HeaderBytes),
                values.Count, step, spec.GraphSha256, round.ExpectedSourceSha256!, global: true);
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)).CopyTo(source.AsSpan(TrainingCheckpointEncoding.HeaderBytes));
            round = TrainingShardPlanner.NextRound(round, new TrainingCheckpointReportDto
            {
                RoundIndex = step, Encoding = TrainingCheckpointEncoding.GlobalParameters,
                ShardIndex = -1, SampleCount = 4, TotalSampleCount = 4, BatchCount = 1, OptimizerSteps = 1,
                MeanLoss = loss, SourceSha256 = round.ExpectedSourceSha256!, GraphSha256 = spec.GraphSha256,
                WorkloadSha256 = round.ExpectedWorkloadSha256!, CheckpointBytes = source.Length,
                CheckpointSha256 = Digest(source), ReusableBaseBytes = data.Initial.Length
            });
        }
    }

    internal static async Task<OnnxInferenceOutput[]> MergeAsync(CapturedSgdDto spec, TrainingRoundDto round,
        byte[] source, NamedOnnxValue[] feeds, CompiledOnnxStage[] plan)
    {
        int count = plan[0].MicroBatchCount;
        Guid id = Guid.NewGuid(), task = round.TaskId!.Value;
        var version = SgdMicroBatchDto.Fingerprint(id, round, spec.ProgramSha256, Digest(plan[^1].ModelBytes), count);
        var maximum = checked((int)SgdMicroBatchDto.WireBytes(spec.CheckpointBytes + sizeof(float)));
        var group = new SgdMicroBatchDto(id, round.ExpectedSamples!.Value, version, maximum, []);
        var files = new Dictionary<string, byte[]>();
        var prior = new SgdContributionDto[count - 1];
        // Complete the non-owning ranks in reverse order.
        foreach (int i in Enumerable.Range(0, count - 1).Reverse().Append(count - 1))
        {
            var slice = InferenceTensors.Slice(feeds, i, count, plan[0].SliceInputNames).ToArray();
            var result = Inference.Compare(source, plan, slice);
            var outputs = result.Values.Reverse().Select(x => InferenceTensors.Copy(x, 64 << 20)).ToArray();
            if (i == count - 1) group = group with { Prior = prior };
            var batch = new GradientContribution(group, i, count, plan[^1].OutputNames, outputs);
            if (i == count - 1)
            {
                await batch.MergeAsync(task, (url, _, _) => Task.FromResult(files[url]), default);
                return outputs;
            }
            var packed = batch.Pack(default);
            byte[] data = TensorCodec.Encode(packed.Data!, packed.Dimensions!, group.MaxBytes);
            var producer = Guid.NewGuid();
            var name = ArtifactReference.Create(task, producer, TaskUploadFileType.Output, packed.Name, "igt");
            files.Add(name, data);
            prior[i] = new(producer, name, Digest(data));
        }
        throw new InvalidOperationException();
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TheFirstStageRequiresSpaceForTheCompleteGradientContribution(int allowance)
    {
        var data = Fixture("sgd-shared");
        var spec = data.Descriptor;
        var program = new CapturedSgdProgram(spec, Round(data, 1),
            data.ManifestBytes, data.Graph, data.Initial, default);
        int elements = 1 + data.Parameters.Sum(parameter => parameter.Values.Length);
        int bytes = checked((int)SgdMicroBatchDto.WireBytes(elements * sizeof(float)));
        var limits = new OnnxCompilationDto(16L << 20, 2) { MaxGradientContributionBytes = bytes + allowance };
        var feeds = data.Inputs.Concat(data.Targets).ToArray();
        using var enumerator = Compiler.CompileSource(program.Freeze(), feeds, 0, null,
            2, default, 3, Pcs, limits, canReplicateInputs: true, gradients: spec).GetEnumerator();
        if (allowance < 0)
            Assert.Contains("transfer limit", Assert.Throws<NotSupportedException>(() => enumerator.MoveNext()).Message);
        else Assert.True(enumerator.MoveNext());
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("sum")]
    [InlineData("square")]
    [InlineData("mix")]
    [InlineData("inference")]
    [InlineData("index")]
    public void RefuseNonSeparableObjectivesBeforeAnyStageUpload(string variant)
    {
        var data = Fixture(variant == "index" ? "sgd-onnx-classification-v3" : "sgd-shared");
        var spec = data.Descriptor;
        var program = new CapturedSgdProgram(spec, Round(data, 1),
            data.ManifestBytes, data.Graph, data.Initial, default);
        var model = ModelProto.Parser.ParseFrom(program.Freeze());
        var graph = model.Graph;
        var feed = data.Inputs.Concat(data.Targets).ToArray();
        if (variant == "index")
        {
            var op = graph.Node.Single(n => n.OpType == "SoftmaxCrossEntropyLoss");
            op.Attribute.Add(new AttributeProto { Name = "ignore_index", I = -1,
                Type = AttributeProto.Types.AttributeType.Int });
        }
        if (variant == "sum") graph.Node.Single(n => n.OpType == "ReduceMean").OpType = "ReduceSum";
        if (variant is "square" or "mix")
        {
            var last = graph.Node.Single(n => n.Output.Contains(spec.Gradients[0]));
            int slot = last.Output.IndexOf(spec.Gradients[0]);
            last.Output[slot] = "averaged";
            graph.Node.Add(Op("Mul", ["averaged", variant == "square" ? "averaged" : spec.Loss], spec.Gradients[0]));
        }
        using var enumerator = Compiler.CompileSource(model.ToByteArray(), feed, 0, null, 2, default, 3,
            Pcs, null, canReplicateInputs: true, gradients: variant == "inference" ? null : spec).GetEnumerator();
        Assert.Throws<NotSupportedException>(() => enumerator.MoveNext());
    }
}
