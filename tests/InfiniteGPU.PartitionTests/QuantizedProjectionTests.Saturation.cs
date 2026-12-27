using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class QuantizedProjectionTests
{
    // Per ONNX QLinearMatMul, round the quotient to nearest even *before* adding
    // the output zero point. Out-of-range values saturate rather than wrapping.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SaturationAndHalfwayProductsAreExactOnUnequalColumnAndRowBands(bool signed, bool signedWeight)
    {
        int[] rows = [-128, -127, -63, -5, -3, -1, 0, 1, 3, 5, 7, 11, 64, 126, 127];
        int[] columns = [-128, -1, 1, 4, 127];
        int outputZero = signed ? 3 : 127;
        var sample = QuantizedFixture.Signed(false, signed, signedWeight, signed);
        var graph = sample.Model.Graph;
        void Set(string name, byte[] bytes) =>
            graph.Initializer.Single(t => t.Name == name).RawData = ByteString.CopyFrom(bytes);

        // Only one lane contributes. The reference does not use a matrix-product kernel.
        const int depth = 17;
        var input = new sbyte[rows.Length * depth];
        for (int row = 0; row < rows.Length; row++) input[row * depth] = checked((sbyte)rows[row]);
        sample.Inputs[0] = signed
            ? Input("x", input, 5, 3, depth)
            : Input("x", input.Select(value => (byte)(value + 128)).ToArray(), 5, 3, depth);
        var weight = Enumerable.Repeat(signedWeight ? (byte)0 : (byte)128, depth * columns.Length).ToArray();
        for (int i = 0; i < columns.Length; ++i)
            weight[i] = unchecked((byte)(columns[i] + (signedWeight ? 0 : 128)));
        Set("weight", weight);
        Set("scales", columns.SelectMany(_ => BitConverter.GetBytes(0.5f)).ToArray());
        Set("yzero", [(byte)outputZero]);

        var expected = rows.SelectMany(x => columns.Select(w =>
            Math.Clamp((int)Math.Round(x * w * .5, MidpointRounding.ToEven) + outputZero,
                signed ? -128 : 0, signed ? 127 : 255))).ToArray();
        var original = sample.Model.ToByteArray();
        var plan = Compile(sample, 3, 3);
        Assert.Equal(4, plan.Length);
        var results = new List<int>();
        for (int i = 0; i < 3; i++)
        {
            var feeds = InferenceTensors.Slice(sample.Inputs, i, 3, plan[0].SliceInputNames).ToArray();
            var value = Inference.Compare(original, plan, feeds)["y"];
            results.AddRange(signed ? value.AsTensor<sbyte>().Select(x => (int)x) :
                value.AsTensor<byte>().Select(x => (int)x));
        }
        Assert.Equal(expected, results);
    }
}
