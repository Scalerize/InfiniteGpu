using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class FusedRowTests
{
    private static CompiledOnnxStage[] Compile(SharedInputFixture data, int batches, int requested = 2)
    {
        const int ram = 64 << 20;
        var limits = new OnnxCompilationDto(ram, 8) { MaxAutoMicroBatches = 3, MaxStageRuns = 32 };
        return Compiler.CompileSource(data.Model.ToByteArray(), data.Inputs, 0, null,
            requested, default, batches, [new(ram, 1 << 30), new(ram, 1 << 30)], limits,
            canReplicateInputs: true).ToArray();
    }

    [Theory]
    [InlineData("Gelu")]
    [InlineData("FastGelu")]
    [InlineData("BiasGelu")]
    [InlineData("FusedMatMul")]
    [InlineData("Transposed")]
    [InlineData("FusedGemm")]
    [InlineData("FusedConv")]
    [InlineData("Group18")]
    [InlineData("Group21")]
    [InlineData("RMSNormalization")]
    [InlineData("SkipLayerNormalization")]
    [InlineData("SkipSimplifiedLayerNormalization")]
    [InlineData("SkipSum")]
    [InlineData("SkipSimplifiedSum")]
    [InlineData("EmbedLayerNormalization")]
    [InlineData("Positions")]
    public void FusedOperatorsRetainSampleOrderAcrossLayers(string name) =>
        Compare(Floating(name), KernelProfileDto.SpecializedShapes);

    [Theory]
    [InlineData("MatMulIntegerToFloat")]
    [InlineData("PerChannel")]
    [InlineData("QLinearMatMul")]
    [InlineData("SingleScale")]
    [InlineData("QLinearConv")]
    [InlineData("ConvChannels")]
    [InlineData("QLinearAdd")]
    [InlineData("QLinearMul")]
    [InlineData("PairedMul")]
    [InlineData("QLinearAveragePool")]
    [InlineData("QLinearGlobalAveragePool")]
    [InlineData("QLinearSoftmax")]
    public void QuantizedOutputsMatchTheUnsplitCpuGraph(string name) =>
        Compare(Quantized(name), name == "PerChannel" ? 0 : KernelProfileDto.Quantized);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FourBitProjectionPreservesBlockGeometry(bool bias, bool defaultPrecision)
    {
        var data = Packed(bias);
        if (defaultPrecision) data.Model.Graph.Node[0].Attribute.RemoveAt(4);
        Compare(data, KernelProfileDto.Quantized);
    }

    private static void Compare(SharedInputFixture data, int operators)
    {
        const int count = 3;
        byte[] source = data.Model.ToByteArray();
        VerifyProfile(source, operators);
        var expected = Inference.Run(source, data.Inputs);
        var plan = Compile(data, count);
        Assert.Equal(2, plan.Length);
        Assert.All(plan, stage => Assert.Equal(count, stage.MicroBatchCount));
        var varying = data.Model.Graph.Input.Where(t =>
                t.Type.TensorType.Shape.Dim.FirstOrDefault()?.DimParam == "batch")
            .Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(varying, plan[0].SliceInputNames ?? data.Inputs.Select(i => i.Name).Order().ToArray());

        var concatenated = new Dictionary<string, List<float>>();
        foreach (var name in expected.Keys) concatenated[name] = [];
        for (int batch = 0; batch < count; ++batch)
        {
            var feeds = InferenceTensors.Slice(data.Inputs, batch, count, plan[0].SliceInputNames).ToArray();
            Assert.Equal(data.Inputs.Select(t => t.Name), feeds.Select(t => t.Name));
            for (int i = 0; i < feeds.Length; i++)
                if (!varying.Contains(feeds[i].Name)) Assert.Same(data.Inputs[i], feeds[i]);
            var actual = Inference.Compare(source, plan, feeds);
            foreach (var (name, tensor) in actual)
            {
                var chunk = Floats(tensor);
                int rows = batch == 0 ? 1 : 2;
                Assert.Equal(rows * Floats(expected[name]).Length / Rows, chunk.Length);
                concatenated[name].AddRange(chunk);
            }
        }
        foreach (var (name, tensor) in expected)
        {
            var original = Floats(tensor);
            var results = concatenated[name];
            Assert.Equal(original.Length, results.Count);
            if (name == "y")
            {
                int width = original.Length / Rows;
                Assert.False(original.AsSpan(0, width).SequenceEqual(original.AsSpan(width, width)));
            }
            for (int i = 0; i < results.Count; ++i)
                Assert.InRange(Math.Abs(original[i] - results[i]), 0, name == "y" ? 1e-5f : 0f);
        }
    }

    private static float[] Floats(NamedOnnxValue value) => value.Name == "mask_index"
        ? value.AsTensor<int>().Select(i => (float)i).ToArray()
        : value.AsTensor<float>().ToArray();
}
