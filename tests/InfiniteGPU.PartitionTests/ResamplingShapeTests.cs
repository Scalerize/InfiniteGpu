using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OperatorShapeTests
{
    [Theory]
    [InlineData("Celu")]
    [InlineData("EyeLike")]
    [InlineData("Hardmax")]
    [InlineData("Shrink")]
    [InlineData("ThresholdedRelu")]
    [InlineData("LpNormalization")]
    [InlineData("Mish")]
    public void ElementwiseAndNormalizedOutputsDoNotNeedADeclaredShape(string name) =>
        Compare(Op(name, ["x"], "hidden"), [Data("x", 5, 6)], [5, 6], 18);

    [Fact]
    public void NumericAxesAndBroadcastingPreserveBatchAndSequence()
    {
        Compare(Op("MeanVarianceNormalization", ["x"], "hidden"), [Data("x", 3, 2, 4, 6)], [3, 2, 4, 6]);
        Compare(Op("CumSum", ["x", "axis"], "hidden"), [Data("x", 3, 5), Input("axis", new[] { -1L })], [3, 5]);
        Compare(Op("ReverseSequence", ["x", "len"], "hidden"),
            [Data("x", 3, 2, 5), Input("len", new[] { 1L, 3 }, 2)], [3, 2, 5]);
        Compare(Op("PRelu", ["x", "s"], "hidden"), [Data("x", 2, 3, 5), Data("s", 3, 1)], [2, 3, 5]);
        Compare(Op("Det", ["x"], "hidden"), [Data("x", 2, 4, 3, 3)], [2, 4]);
    }

    [Theory]
    [InlineData("BlackmanWindow")]
    [InlineData("HammingWindow")]
    [InlineData("HannWindow")]
    public void SpectrumWindowsReadTheScalarSize(string name) =>
        Compare(Op(name, ["size"], "hidden"), [Input("size", new[] { 12L })], [12]);

    [Fact]
    public void MelBandCountsAndOddFourierSizes()
    {
        var op = Op("MelWeightMatrix", ["bands", "size", "rate", "low", "high"], "hidden");
        Compare(op, [Input("bands", new[] { 8L }), Input("size", new[] { 63L }), Input("rate", new[] { 16000L }),
            Input("low", new[] { 100f }), Input("high", new[] { 6000f })], [32, 8]);
    }

    [Fact]
    public void ImageFoldingUsesSpatialBlockSizesAndStride()
    {
        var op = Op("Col2Im", ["x", "size", "block"], "hidden");
        op.Attribute.Add(Vector("strides", 2, 1));
        Compare(op, [Data("x", 2, 12, 8), Input("size", new[] { 5L, 5 }, 2),
            Input("block", new[] { 3L, 2 }, 2)], [2, 2, 5, 5], 18);
    }

    [Fact]
    public void FeaturePyramidsAndRestoredIndices()
    {
        var pool = Op("LpPool", ["x"], "hidden");
        pool.Attribute.Add([Vector("kernel_shape", 2, 3), Vector("strides", 2, 2)]);
        Compare(pool, [Data("x", 2, 5, 4, 8)], [2, 5, 2, 3]);
        Compare(Op("GlobalLpPool", ["x"], "hidden"), [Data("x", 2, 3, 4, 5)], [2, 3, 1, 1]);
        var unpool = Op("MaxUnpool", ["x", "i"], "hidden");
        unpool.Attribute.Add([Vector("kernel_shape", 2, 2), Vector("strides", 2, 2)]);
        var indices = Input("i", new[] { 0L, 7, 9, 14 }, 1, 1, 2, 2);
        Compare(unpool, [Data("x", 1, 1, 2, 2), indices], [1, 1, 4, 4]);
        unpool.Input.Add("extent");
        Compare(unpool, [Data("x", 1, 1, 2, 2), indices, Input("extent", new[] { 1L, 1, 4, 5 }, 4)], [1, 1, 4, 5]);
    }

    [Fact]
    public void RegionOperatorsKeepOneOutputPerBox()
    {
        var roi = Op("RoiAlign", ["input", "rectangles", "ids"], "hidden");
        roi.Attribute.Add([Number("output_height", 3), Number("output_width", 2)]);
        Compare(roi, [Data("input", 1, 3, 5, 7),
            Input("rectangles", new[] { 0f, 0, 3, 2, 1, 2, 4, 4 }, 2, 4), Input("ids", new[] { 0L, 0 }, 2)],
            [2, 3, 3, 2]);
        var max = Op("MaxRoiPool", ["input", "rectangles"], "hidden");
        max.Attribute.Add(Vector("pooled_shape", 2, 3));
        Compare(max, [Data("input", 1, 4, 5, 7),
            Input("rectangles", new[] { 0f, 0, 0, 3, 2, 0, 1, 2, 4, 4 }, 2, 5)], [2, 4, 2, 3]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void AffineGridHasOneCoordinatePerSpatialAxis(int rank)
    {
        long[] shape = rank == 3 ? [2, 7, 3, 4, 5] : [2, 7, 4, 5];
        Compare(Op("AffineGrid", ["theta", "size"], "hidden"),
            [Data("theta", 2, rank, rank + 1), Input("size", shape, shape.Length)],
            rank == 3 ? [2, 3, 4, 5, 3] : [2, 4, 5, 2], 20);
    }

    [Fact]
    public void NumericVectorizerAcceptsTokenIdsAndRepeatedOutputColumns()
    {
        var op = Op("TfIdfVectorizer", ["data"], "hidden");
        op.Attribute.Add([Number("max_gram_length", 1), Number("min_gram_length", 1), Number("max_skip_count", 0),
            Vector("ngram_counts", 0), Vector("ngram_indexes", 0, 2, 1, 2), Vector("pool_int64s", 2, 4, 6, 8),
            Text("mode", "TF")]);
        Compare(op, [Input("data", new[] { 2L, 4, 8, 8, 3, 6, 6, 0 }, 2, 4)], [2, 3]);
    }

    [Fact]
    public void TemplateShapesDoNotHideInvalidResamplingContracts()
    {
        var op = Op("CenterCropPad", ["x", "shape"], "hidden");
        op.Attribute.Add(Vector("axes", -1, 1));
        TensorLayout?[] inputs = [new(1, [4, 6, 8]), new(7, [2], [12, 3])];
        Assert.Equal([4L, 3, 12], Predict(op, inputs).Dimensions);
        op.Attribute[0] = Vector("axes", 1, -2);
        Assert.Throws<InvalidOperationException>(() => Predict(op, inputs, declaration: new(1, [2])));
        Assert.Throws<InvalidOperationException>(() => Predict(Op("PRelu", ["x", "s"], "out"),
            [new(1, [1, 5]), new(1, [3, 5])]));
        Assert.Throws<InvalidOperationException>(() => Predict(Op("Det", ["x"], "out"), [new(1, [4, 2, 3])]));
        var fold = Op("Col2Im", ["x", "size", "block"], "out");
        Assert.Throws<InvalidOperationException>(() => Predict(fold,
            [new(1, [1, 8, 10]), new(7, [2], [4, 4]), new(7, [2], [2, 2])]));
        var pool = Op("MaxUnpool", ["x", "i"], "out");
        pool.Attribute.Add([Vector("kernel_shape", 2, 2), Vector("strides", long.MaxValue, 1)]);
        Assert.Throws<OverflowException>(() => Predict(pool, [new(1, [1, 1, 3, 2]), new(7, [1, 1, 3, 2])]));
    }

    [Fact]
    public void OutputTypePrecedenceAndLegacyTopK()
    {
        var dequant = Op("DequantizeLinear", ["x", "scale"], "out");
        dequant.Attribute.Add(Number("output_dtype", 10));
        Assert.Equal(10, Predict(dequant, [new(2, [4, 3]), new(1, [])], 23).ElementType);
        var quant = Op("QuantizeLinear", ["x", "scale", "zero"], "out");
        quant.Attribute.Add(Number("output_dtype", 2));
        Assert.Throws<InvalidOperationException>(() => Predict(quant, [new(1, [4, 3]), new(1, []), new(3, [])]));
        var top = Op("TopK", ["x"], "v", "i");
        top.Attribute.Add(Number("k", 2));
        Assert.Equal([4L, 2], Predict(top, [new(1, [4, 9])], 9).Dimensions);
        Assert.Equal(7, Predict(top, [new(1, [4, 9])], 9, output: 1).ElementType);
    }

    [Fact]
    public void RandomOperatorsKeepTheirStatefulSemantics()
    {
        var op = Op("RandomNormal", [], "out");
        op.Attribute.Add([Number("dtype", 11), Vector("shape", 3, 5)]);
        Assert.Equal(11, Predict(op, []).ElementType);
        Assert.Equal([3L, 5], Predict(op, []).Dimensions);
        var sample = Op("Multinomial", ["x"], "out");
        sample.Attribute.Add(Number("sample_size", 3));
        Assert.Equal([5L, 3], Predict(sample, [new(1, [5, 23])]).Dimensions);
        foreach (var name in new[] { "RandomNormal", "RandomUniform", "RandomNormalLike", "RandomUniformLike",
                     "Bernoulli", "Multinomial" })
            Assert.Equal(OperatorEffects.Random, OperatorSchemas.Standard.Resolve(new("", name, 21)).Effects);
    }
}
