using System.Runtime.InteropServices;
using Google.Protobuf;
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

/// <summary>A captured pure gradient program can move activations and their adjoints
/// through the same stage compiler and IGT codec. An optimizer owns each parameter once.</summary>
public sealed class SgdProjectionTests(ITestOutputHelper log)
{
    [BridgeParityTests.BridgeTheory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(1, 1, false)]
    [InlineData(1, 0, false)]
    [InlineData(2, 0, false)]
    [InlineData(2, 3, false)]
    [InlineData(2, 2, true)]
    public void PairedBertInferencePreservesIndependentSamples(int batches, int requested = 1, bool tensor = false)
    {
        string directory = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, "paired-transformers");
        var bytes = File.ReadAllBytes(Path.Combine(directory, "inference", "model.onnx"));
        var feeds = new[] { "input_ids", "attention_mask" }.Select(name =>
            NumpyTensor.Decode(name, File.ReadAllBytes(Path.Combine(directory, name + ".npy")))).ToArray();
        long limit = requested == 0 ? 48 << 10 : 64 << 20;
        var plan = Compiler.CompileSource(bytes, feeds, limit, null, requested, default, batches,
            [new(64 << 20, 1L << 30), new(64 << 20, 1L << 30)], null, tensorParallel: tensor).ToArray();
        log.WriteLine($"Paired BERT, {batches} batches, requested={requested}, tensor={tensor}, stages={plan.Length}, " +
            $"peak={plan.Max(s => s.EstimatedMemoryBytes)}, exchange={plan.Sum(s => s.TransferBytes)}.");
        Assert.All(plan, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, limit));
        if (tensor) Assert.All(AttentionTests.AssertHeads(plan, requested), stage =>
            Assert.True(ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph.Node.Count(n => n.OpType == "MatMul") >= 5));
        else if (requested != 0) Assert.Equal(requested, plan.Length);
        else Assert.True(plan.Length > 1);
        var full = Inference.Run(bytes, feeds)["logits"].AsTensor<float>().ToArray();
        var reference = NumpyTensor.Decode("logits", File.ReadAllBytes(Path.Combine(directory, "expected", "logits.npy")))
            .AsTensor<float>().ToArray();
        var computed = Enumerable.Range(0, batches).SelectMany(index =>
        {
            var slice = InferenceTensors.Slice(feeds, index, batches).ToArray();
            return Inference.Compare(bytes, plan, slice)["logits"].AsTensor<float>().ToArray();
        }).ToArray();
        Assert.Equal(full.Length, computed.Length);
        Assert.Equal(reference.Length, computed.Length);
        for (int i = 0; i < full.Length; i++)
        {
            Assert.InRange(Math.Abs(full[i] - computed[i]), 0, 1e-5);
            Assert.InRange(Math.Abs(reference[i] - computed[i]), 0, 1e-5);
        }
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData(1, 0, false, 128)]
    [InlineData(5, 1, false, 65536)]
    [InlineData(1, 1, true, 65536)]
    [InlineData(2, 5, true, 65536)]
    public void PairedBertRejectsImpossibleOptionsBeforeProducingAStage(int batches, int count, bool tensor, long target)
    {
        string directory = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, "paired-transformers");
        var bytes = File.ReadAllBytes(Path.Combine(directory, "inference", "model.onnx"));
        var feeds = new[] { "input_ids", "attention_mask" }.Select(name =>
            NumpyTensor.Decode(name, File.ReadAllBytes(Path.Combine(directory, name + ".npy")))).ToArray();
        using var stages = Compiler.CompileSource(bytes, feeds, target, null, count, default, batches,
            null, null, tensorParallel: tensor).GetEnumerator();
        if (target == 128) Assert.Throws<InvalidOperationException>(() => stages.MoveNext());
        else Assert.Throws<NotSupportedException>(() => stages.MoveNext());
    }

    [Theory]
    [InlineData(2, 7)]
    [InlineData(3, 7)]
    [InlineData(4, 7)]
    [InlineData(4, 1)]
    public void TensorPlanBoundsTheNumberOfProductsAndBiasOwners(int ranks, int columns)
    {
        var m = Model();
        m.Graph.Input.Add(Tensor("x", 1, 1, 9));
        m.Graph.Initializer.Add(new TensorProto { Name = "weight", DataType = 1, Dims = { 9, columns },
            FloatData = { Enumerable.Range(1, 9 * columns).Select(i => i * .125f) } });
        m.Graph.Initializer.Add(new TensorProto { Name = "bias", DataType = 1, Dims = { columns },
            FloatData = { Enumerable.Repeat(3f, columns) } });
        m.Graph.Node.Add(Op("Gemm", ["x", "weight", "bias"], "y"));
        m.Graph.Output.Add(Tensor("y", 1, 1, columns));
        var inputs = new[] { Input("x", Enumerable.Range(1, 9).Select(i => i - 5f).ToArray(), 1, 9) };
        var bytes = m.ToByteArray();
        var stages = Compiler.CompileSource(bytes, inputs, 64 << 20, null, ranks,
            default, 1, null, null, tensorParallel: true).ToArray();
        Assert.Equal(ranks + 1, stages.Length);
        Assert.Equal(Enumerable.Range(0, ranks), stages[^1].PredecessorIndices);
        Assert.All(stages.Take(ranks), stage => Assert.Empty(stage.PredecessorIndices));
        Inference.Compare(bytes, stages, inputs);
    }

    [Fact]
    public void TensorPlanRejectsASequentialOnlyGraph()
    {
        var inputs = new[] { Input("x0", new float[64], 1, 64) };
        Assert.Throws<NotSupportedException>(() => Compiler.CompileSource(Chain(5).ToByteArray(),
            inputs, 64 << 20, null, 2, default, 1, null, null, tensorParallel: true).ToArray());
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-onnx-gradients")]
    [InlineData("sgd-onnx-classification")]
    [InlineData("sgd-onnx-scalar")]
    [InlineData("sgd-gradients")]
    [InlineData("sgd-transformers")]
    [InlineData("sgd-auto-text")]
    [InlineData("sgd-auto-vision")]
    [InlineData("sgd-auto-audio")]
    public void GradientsCrossCutsAndParametersResumeOnAnotherPlan(string sample)
    {
        string directory = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        var data = new SgdFixture(directory);
        var feeds = data.Inputs.Concat(data.Targets).ToArray();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        using var reference = new InferenceSession(data.Graph, options);
        var updated = data.Parameters.ToDictionary(x => x.Name, x => x.Values.ToArray());
        for (int step = 0; step < 3; ++step)
        {
            // Pin one version for all ranks. A retried step must use the same initializers.
            var model = ModelProto.Parser.ParseFrom(data.Graph);
            foreach (var (name, value) in updated)
            {
                var tensor = model.Graph.Initializer.Single(t => t.Name == name);
                tensor.FloatData.Clear();
                tensor.RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(value.AsSpan()));
                model.Graph.Input.Remove(model.Graph.Input.Single(p => p.Name == name));
            }
            bool tensorCut = step == 1;
            int count = step == 0 ? 3 : 2;
            var bytes = model.ToByteArray();
            var stages = Compiler.CompileSource(bytes, feeds, 64 << 20, null, count,
                default, 1, null, null, tensorParallel: tensorCut).ToArray();
            if (tensorCut)
            {
                Assert.InRange(stages.Length, count + 1, count + 2);
                Assert.Contains(stages, stage => stage.PredecessorIndices.Count >= count);
            }
            else Assert.Equal(count, stages.Length);
            Assert.Contains(stages, s => s.PredecessorIndices.Count != 0);
            if (tensorCut)
            {
                var operators = stages.SelectMany(s => Parser.Deserialize(s.ModelBytes).Graph.Node).ToArray();
                int Products(IEnumerable<NodeProto> nodes) => nodes.Count(n => n.OpType is "Gemm" or "MatMul" or "Gather" or "Conv");
                Assert.True(Products(operators) > Products(model.Graph.Node));
            }
            var result = Inference.Compare(bytes, stages, feeds);
            var expected = step == 0 ? data.Expected : data.Evaluate(reference);
            double maximum = 0;
            foreach (var (name, value) in expected)
            {
                var values = result[name].AsTensor<float>().ToArray();
                Assert.Equal(value.Length, values.Length);
                for (int i = 0; i < values.Length; ++i)
                    maximum = Math.Max(maximum, Math.Abs(value[i] - values[i]));
            }
            Assert.InRange(maximum, 0, 2e-5);
            foreach (var p in data.Parameters)
            {
                var gradient = result[p.Gradient].AsTensor<float>().ToArray();
                for (int i = 0; i < p.Values.Length; ++i)
                {
                    p.Values[i] -= .1f * expected[p.Gradient][i];
                    updated[p.Name][i] -= .1f * gradient[i];
                    Assert.InRange(Math.Abs(updated[p.Name][i] - p.Values[i]), 0, 2e-6);
                }
            }
            log.WriteLine($"{sample}, update {step + 1}, {stages.Length} stages, tensor={tensorCut}, " +
                $"transfer {stages.Sum(stage => stage.TransferBytes)} bytes, max error {maximum:E4}.");
        }
    }
}
