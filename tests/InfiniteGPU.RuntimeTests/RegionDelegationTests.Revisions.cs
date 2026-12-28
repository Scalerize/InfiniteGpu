using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionDelegationTests
{
    [Theory]
    [InlineData(RunTarget.Network, "/api/tasks")]
    [InlineData(RunTarget.Personal, "/api/personal/tasks")]
    [InlineData(RunTarget.Mixed, "/api/mixed/tasks")]
    public async Task RemoteSessionUsesTwoAuthorizedCallsForDifferentKernelRevisions(RunTarget target, string path)
    {
        var sample = new RandomSample(SampleDistribution.Bernoulli, ScalarType.Float32, 1);
        var region = new Region([Scalar], [new(sample, [0]), new(new Swish(), [1])], [2], 4096);
        // The Bernoulli grant also reserves two probability-sized buffers and one output scratch.
        using var worker = new Scheduler(target, path) { ExpectedWork = [(4, 20), (1, 8)] };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(target, new(2, 4096, 60, Scope), default);
        var progress = new List<RegionProgress>();
        await using (var session = offer.Accept(Scope, target, 0, 5, progress.Add, default))
        {
            var result = session.Execute(region, [BitConverter.GetBytes(1f)], Automatic, default);
            Assert.Equal(1 / (1 + MathF.Exp(-1)), BitConverter.ToSingle(Assert.Single(result.Tensors)), 5);
            Assert.Null(result.Delegation);
        }
        Assert.Equal(2, progress[^1].Operations);
        Assert.Equal(2, worker.Calls);
        Assert.Equal(2, worker.Receipts);
        Assert.Equal(1, worker.Closed);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DifferentKernelRevisionsAreSplitBeforeAnyPhysicalCall(bool olderFirst, bool sample)
    {
        const int budget = 1 << 20;
        var relu = new TensorOperation(OperationKind.Relu);
        Region program;
        byte[][] inputs;
        if (sample)
        {
            var random = new RandomSample(SampleDistribution.Bernoulli, ScalarType.Float32, 1);
            program = new([Scalar], [new(random, [0]), new(relu, [1]), new(new Swish(), [2])], [3], budget);
            inputs = [BitConverter.GetBytes(1f)];
        }
        else
        {
            TensorSpec[] ports = [new(ScalarType.Float32, [1, 1, 2, 2]), new(ScalarType.Float32, [1, 5])];
            RegionStep pool = new(RoiPooling.Max(1, 1), [0, 1]);
            program = olderFirst
                ? new(ports, [pool, new(relu, [2]), new(new Swish(), [3])], [4], budget)
                : new(ports, [new(new Swish(), [0]), new(relu, [2]), new(RoiPooling.Max(1, 1), [3, 1])], [4], budget);
            inputs = [Encode(1, 2, 3, 4), Encode(0, 0, 0, 1, 1)];
        }

        Assert.True(RegionBatch.RequiresSplit(program, default));
        var imports = new List<long>();
        var graphs = new RegionGraphCache();
        await Assert.ThrowsAsync<RegionLimitException>(() =>
            RegionBatch.ExecuteAsync(program, inputs, graphs, 1, budget, 1m, 2m, Run, default));
        await Assert.ThrowsAsync<RegionLimitException>(() =>
            RegionBatch.ExecuteAsync(program, inputs, graphs, 2, budget, 1m, 1m, Run, default));
        await Assert.ThrowsAsync<RegionLimitException>(() =>
            RegionBatch.ExecuteAsync(program, inputs, graphs, 2, 1, 1m, 2m, Run, default));
        Assert.Empty(imports);
        var result = await RegionBatch.ExecuteAsync(program, inputs, graphs, 2, budget, 1m, 2m, Run, default);
        Assert.Equal(olderFirst ? new long[] { 18, 24 } : [24, 18], imports);
        float value = sample ? 1 : 4;
        Assert.Equal(value / (1 + MathF.Exp(-value)), BitConverter.ToSingle(Assert.Single(result.Tensors)), 5);

        static byte[] Encode(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

        Task<RegionResult> Run(Region part, IReadOnlyList<byte[]> data, RegionPackage package, CancellationToken ct)
        {
            Assert.False(RegionBatch.RequiresSplit(part, ct));
            Assert.Equal(imports.Count == 0 ? 2 : 1, part.Steps.Length);
            var envelope = ModelProto.Parser.ParseFrom(package.Graph);
            var executable = RegionModel.HasProgram(envelope)
                ? RegionModel.Compile(PortableRegionGraph.Read(package.Graph, ct), ct)
                : package.Graph;
            var model = ModelProto.Parser.ParseFrom(executable);
            imports.Add(Assert.Single(model.OpsetImport).Version);
            // Rebuild using only the transferred bytes, including remapped operands at the cut.
            using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
            using var session = new InferenceSession(executable, options);
            var feeds = data.Select((bytes, i) => NamedOnnxValue.CreateFromTensor(model.Graph.Input[i].Name,
                new DenseTensor<float>(MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray(),
                    part.Values[i].Dimensions.Select(d => checked((int)d)).ToArray()))).ToArray();
            using var outputs = session.Run(feeds);
            byte[] output = Encode(Assert.Single(outputs).AsTensor<float>().ToArray());
            return Task.FromResult(new RegionResult([output], new(Processor.Cpu, "CPUExecutionProvider"),
                TimeSpan.Zero, []));
        }
    }
}
