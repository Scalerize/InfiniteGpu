using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class TransposedConvolutionTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void OnnxAndTorchShareGroupedDilatedConvolution(int rank, bool bias)
    {
        long[] stride = Repeat(2), padding = Repeat(1), dilation = Repeat(1), extra = Repeat(1);
        dilation[0] = 2;
        long[] kernel = Repeat(2);
        kernel[0] = 3;
        var specs = new List<TensorSpec>
        {
            new(ScalarType.Float32, [1, 4, .. Repeat(3)]), new(ScalarType.Float32, [4, 3, .. kernel])
        };
        if (bias) specs.Add(new(ScalarType.Float32, [6]));
        var values = specs.Select((spec, i) => Enumerable.Range(0, spec.Bytes / sizeof(float))
            .Select(j => (float)((j * 7 + 3 * i) % 17 - 8) / 8).ToArray()).ToArray();
        var buffers = values.Select(x => MemoryMarshal.AsBytes(x.AsSpan()).ToArray()).ToArray();
        var node = new NodeProto
        {
            OpType = "ConvTranspose", Output = { $"t{specs.Count}" }, Attribute =
            {
                Integer("group", 2), Vector("kernel_shape", kernel), Vector("strides", stride),
                Vector("dilations", dilation), Vector("pads", [.. padding, .. padding]), Vector("output_padding", extra)
            }
        };
        foreach (int i in Enumerable.Range(0, specs.Count)) node.Input.Add($"t{i}");

        long[] spatial = Repeat(5);
        spatial[0] = 8;
        var expected = Reference(spatial);
        var torch = AtenOperations.Resolve($"conv_transpose{rank}d", rank == 1 ? "" : "input")!;
        var attributes = new AtenArgument[] { new AtenIntegers("stride", stride), new AtenIntegers("padding", padding),
            new AtenIntegers("output_padding", extra), new AtenInteger("groups", 2), new AtenIntegers("dilation", dilation) };
        var first = Build(AtenOperations.Bind(torch, specs, new(attributes)));
        var general = AtenOperations.Resolve("convolution", "")!;
        var second = Build(AtenOperations.Bind(general, specs, new([.. attributes, new AtenFlag("transposed", true)])));
        Assert.Equal(RegionModel.Compile(first, default), RegionModel.Compile(second, default));

        foreach (int opset in new[] { 7, 11, 22 })
        {
            var operation = OnnxOperations.Normalize(node, opset, rank + 2);
            var program = Build(operation);
            var lowered = RegionModel.Compile(program, default);
            Assert.Equal(RegionModel.Compile(first, default), lowered);
            long[] shape = [1, 6, .. spatial];
            Assert.Equal(shape, program.Values[^1].Dimensions.ToArray());
            Assert.Equal(values[0].Length * 2L * values[1].Length / 4 + (bias ? expected.Length : 0), RegionWork.Estimate(program));
            var original = ModelProto.Parser.ParseFrom(lowered);
            original.OpsetImport[0].Version = opset;
            original.Graph.Node[0] = node;
            using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
            using var source = new InferenceSession(original.ToByteArray(), options);
            using var native = source.Run(values.Select((v, i) => NamedOnnxValue.CreateFromTensor($"t{i}",
                new DenseTensor<float>(v, specs[i].Dimensions.Select(d => (int)d).ToArray()))).ToArray());
            Assert.Equal(expected, native.Single().AsTensor<float>().ToArray());
            Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(
                Cpu.Execute(program, buffers, default, default).Tensors.Single()).ToArray());
        }

        Region Build(PortableOperation? operation) => new(specs,
            [new(Assert.IsType<TransposedConvolution>(operation), [.. Enumerable.Range(0, specs.Count)])],
            [specs.Count], 1 << 20);
        long[] Repeat(int value) => Enumerable.Repeat((long)value, rank).ToArray();

        // Independent, direct scatter into grouped output planes. All fixture values are binary fractions.
        float[] Reference(long[] output)
        {
            int area = (int)output.Aggregate(1L, (n, v) => n * v);
            int plane = values[0].Length / 4, taps = values[1].Length / 12;
            var result = new float[6 * area];
            for (int c = 0; c < 6; c++)
            {
                if (bias) result.AsSpan(c * area, area).Fill(values[2][c]);
                int group = c / 3;
                for (int channel = 2 * group; channel < 2 * group + 2; channel++)
                for (int x = 0; x < plane; x++)
                for (int t = 0; t < taps; t++)
                {
                    int left = x, filter = t, offset = 0, scale = 1;
                    for (int i = rank - 1; i >= 0; i--)
                    {
                        int k = (int)kernel[i], limit = (int)output[i];
                        int coordinate = (left % 3) * 2 - 1 + (filter % k) * (int)dilation[i];
                        if (coordinate < 0 || coordinate >= limit) { offset = -1; break; }
                        offset += coordinate * scale;
                        scale *= limit;
                        left /= 3;
                        filter /= k;
                    }
                    if (offset >= 0)
                        result[c * area + offset] += values[0][channel * plane + x] * values[1][(channel * 3 + c % 3) * taps + t];
                }
            }
            return result;
        }
    }

    [Theory]
    [InlineData("SAME_UPPER", 0)]
    [InlineData("SAME_LOWER", 1)]
    [InlineData("output_shape", 1)]
    [InlineData("asymmetric", 1)]
    public void OddCropSelectsTheSameSamplesAsTheSourceGraph(string padding, int start)
    {
        var node = new NodeProto { OpType = "ConvTranspose", Input = { "t0", "t1" }, Output = { "t2" },
            Attribute = { Vector("strides", [2]), padding switch
            {
                "output_shape" => Vector("output_shape", [6]),
                "asymmetric" => Vector("pads", [1, 0]),
                _ => new AttributeProto { Name = "auto_pad", Type = Attr.String, S = ByteString.CopyFromUtf8(padding) }
            } } };
        var op = Assert.IsType<TransposedConvolution>(OnnxOperations.Normalize(node, 11, 3));
        var input = new TensorSpec(ScalarType.Float32, [1, 1, 3]);
        var region = new Region([input, input], [new(op, [0, 1])], [2], 4096);
        float[] data = [1, 2, 3];
        byte[] buffer = MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
        float[] full = [1, 2, 5, 4, 9, 6, 9];
        float[] expected = full[start..(start + 6)];
        var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
        original.Graph.Node[0] = node;
        original.OpsetImport[0].Version = 11;
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        using var source = new InferenceSession(original.ToByteArray(), options);
        var tensor = new DenseTensor<float>(data, [1, 1, 3]);
        using var native = source.Run([NamedOnnxValue.CreateFromTensor("t0", tensor), NamedOnnxValue.CreateFromTensor("t1", tensor)]);
        Assert.Equal(expected, native.Single().AsTensor<float>().ToArray());
        var result = Cpu.Execute(region, [buffer, buffer], default, default);
        Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(result.Tensors.Single()).ToArray());
    }

    [Fact]
    public void ShapeAndPaddingAttributesRequireTheRightOperatorAndFilter()
    {
        var node = new NodeProto { OpType = "ConvTranspose", Input = { "data", "filter" }, Output = { "result" },
            Attribute = { Vector("strides", [2]), Vector("kernel_shape", [3]), Vector("output_shape", [6]) } };
        var op = Assert.IsType<TransposedConvolution>(OnnxOperations.Normalize(node, 11, 3));
        Assert.Equal(new long[] { 1, 2, 6 }, op.OutputShape([1, 1, 3], [1, 2, 3]));
        Assert.Throws<InvalidDataException>(() => op.OutputShape([1, 1, 3], [1, 2, 2]));
        Assert.Throws<InvalidDataException>(() => op.OutputShape([1, 1, 2], [1, 2, 3]));
        node.OpType = "Conv";
        Assert.Null(OnnxOperations.Normalize(node, 18, 3));
        Assert.Throws<InvalidDataException>(() => new TransposedConvolution(2, 1, false, [2, 2], [], [], [2, 0]));
        Assert.Throws<InvalidDataException>(() => new TransposedConvolution(1, 1, false, [], [], [], [-1]));
        Assert.Throws<InvalidDataException>(() => new TransposedConvolution(1, 2, false, [], [], [], [])
            .OutputShape([1, 3, 5], [3, 2, 3]));
        Assert.Throws<InvalidDataException>(() => new TransposedConvolution(1, 1, false, [], [5], [], [])
            .OutputShape([1, 1, 5], [1, 1, 2]));
        Assert.Throws<OverflowException>(() => new TransposedConvolution(1, 1, false, [long.MaxValue], [], [], [])
            .OutputShape([1, 1, 3], [1, 2, 3]));
    }

    private static AttributeProto Integer(string name, long value) => new() { Name = name, Type = Attr.Int, I = value };
    private static AttributeProto Vector(string name, long[] values) => new() { Name = name, Type = Attr.Ints, Ints = { values } };
}
