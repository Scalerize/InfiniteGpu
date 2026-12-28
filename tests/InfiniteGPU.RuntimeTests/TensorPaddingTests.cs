using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using AttributeType = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorPaddingTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Input = new(ScalarType.Float32, [1, 2, 3, 5]);
    private static readonly float[] Values = [.. Enumerable.Range(0, 30).Select(i => (i - 7) * .125f)];
    private static readonly long[] Counts = [0, 0, 1, 1, 0, 0, 0, 2];

    [Fact]
    public void EveryPadRevisionPreservesOrderValuesAndBoundaries()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        int checks = 0;
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (schema.Name != "Pad" || schema.Since is null) continue;
            Assert.Equal(OperationKind.Pad, OnnxOperations.Kind(schema));
            int revision = schema.Since!.Value;
            int opset = Math.Max(OnnxOperations.MinimumOpset, revision);
            foreach (var mode in Enum.GetValues<BorderMode>())
            {
                if (mode == BorderMode.Wrap && opset < 19) continue;
                var (node, parameters) = Source(opset, mode);
                var original = node;
                if (revision == 1)
                {
                    // The CPU oracle starts at opset 7. Bind the real Pad-1 spelling,
                    // while retaining a separate node compatible with the oracle.
                    original = node.Clone();
                    Assert.Single(original.Attribute, a => a.Name == "pads").Name = "paddings";
                    Assert.Null(OnnxOperations.Normalize(node, revision, 4));
                }
                schema.CheckCall(original.Input, original.Output, original.Attribute.Select(a => a.Name));
                var pad = Assert.IsType<TensorPadding>(OnnxOperations.Normalize(original, revision, 4, padParameters: parameters));
                Assert.Equal(Counts, pad.Pads);
                Assert.Equal(mode, pad.Mode);
                string spelling = mode switch
                {
                    BorderMode.Edge => "replicate",
                    BorderMode.Wrap => "circular",
                    _ => mode.ToString().ToLowerInvariant()
                };
                var attrs = new List<AtenArgument> { new AtenIntegers("pad", [1, 2, 1, 0]), new AtenText("mode", spelling) };
                if (mode == BorderMode.Constant) attrs.Add(new AtenNumber("value", -.375));
                var aten = Assert.IsType<TensorPadding>(Bind("pad", [.. attrs]));
                Assert.Equal(pad.Pads.AsSpan().ToArray(), aten.Pads);
                Assert.Equal((pad.Mode, pad.Value), (aten.Mode, aten.Value));
                Region Build(long budget) => new([Input], [new(pad, [0])], [1], budget);
                var program = Build(1024);
                Assert.Equal(new long[] { 1, 2, 4, 8 }, program.Values[^1].Dimensions);
                Assert.Throws<InvalidDataException>(() => Build(program.TensorBytes - 1));
                byte[] exported = RegionModel.Compile(program, default);
                PortableRoundTrip.Check(program, exported);
                var source = ModelProto.Parser.ParseFrom(exported);
                source.OpsetImport[0].Version = opset;
                source.Graph.Node[0] = node;
                source.Graph.Initializer.Clear();
                if (parameters != null)
                    foreach (var parameter in parameters)
                        if (parameter != null) source.Graph.Initializer.Add(parameter);
                using var session = new InferenceSession(source.ToByteArray(), options);
                using var outputs = session.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(Values, [1, 2, 3, 5]))
                });
                var reference = outputs.Single().AsTensor<float>().ToArray();
                var bytes = MemoryMarshal.AsBytes(Values.AsSpan()).ToArray();
                var actual = cpu.Execute(program, [bytes], default, default);
                Assert.Equal(MemoryMarshal.AsBytes(reference.AsSpan()).ToArray(), Assert.Single(actual.Tensors));
                if (opset == 18 && mode == BorderMode.Constant)
                    StrictGpuOracle.VerifyIfRequested(log, program, [bytes], actual.Tensors);
                checks++;
            }
        }
        Assert.Equal(35, checks);
        log.WriteLine("Verified {0} ONNX Pad cases and {1} values over 10 revisions.", checks, checks * 64);
    }

    [Fact]
    public void RefuseDynamicOrMalformedParametersBeforeExecution()
    {
        var (node, values) = Source(18, BorderMode.Constant);
        var parameters = values!;
        PortableOperation? Read() => OnnxOperations.Normalize(node, 18, 4, padParameters: parameters);
        Assert.Null(OnnxOperations.Normalize(node, 18, 4));
        var scalar = parameters[1]!;
        parameters[1] = null;
        Assert.Null(Read());
        parameters[1] = scalar;
        scalar.FloatData.Add(7);
        Assert.Null(Read());
        scalar.FloatData.Clear();
        scalar.RawData = ByteString.Empty;
        scalar.FloatData.Add(float.PositiveInfinity);
        Assert.Null(Read());
        scalar.FloatData[0] = 3;
        Assert.NotNull(Read());
        // The ONNX schema admits both widths. The pinned ORT shape inference reads
        // constant axes as Int64, so compare canonicalized descriptors here too.
        var wide = Assert.IsType<TensorPadding>(Read());
        var axes = parameters[2] = new TensorProto
        {
            Name = "axes", DataType = 6, Dims = { 2 }, Int32Data = { -1, 2 }
        };
        Assert.Equal(wide.Pads.AsSpan().ToArray(), Assert.IsType<TensorPadding>(Read()).Pads);
        axes.Int32Data[1] = 3;
        Assert.Null(Read());
        axes.Int32Data[1] = -5;
        Assert.Null(Read());
        axes.Int32Data[1] = 2;
        parameters[0]!.Int64Data[0] = long.MaxValue;
        Assert.Null(Read());
        parameters[0]!.Int64Data[0] = 1;
        parameters[0]!.Name = "another";
        Assert.Null(Read());
        Assert.Throws<InvalidDataException>(() => Bind("reflection_pad2d", new AtenIntegers("padding", [1, 1])));
        Assert.Throws<InvalidDataException>(() => Bind("reflection_pad2d", new AtenIntegers("padding", [5, 1, 0, 0])));
        Assert.Throws<InvalidDataException>(() => Bind("_pad_circular", new AtenIntegers("pad", [6, 1, 0, 0])));
        Assert.Throws<InvalidDataException>(() => Bind("constant_pad_nd", new AtenIntegers("pad", [-5, 2])));
        Assert.Throws<NotSupportedException>(() => Bind("_pad_enum", new AtenIntegers("pad", [1, 1]), new AtenInteger("mode", 4)));
        Assert.Throws<NotSupportedException>(() => Bind("pad", new AtenIntegers("pad", [1, 1, 1, 1]),
            new AtenText("mode", "replicate"), new AtenNumber("value", 1)));
    }

    private static PortableOperation Bind(string name, params AtenArgument[] args) =>
        AtenOperations.Bind(AtenOperations.Resolve(name, "")!, [Input], new(args));

    private static (NodeProto, TensorProto?[]?) Source(int opset, BorderMode mode)
    {
        var node = new NodeProto { OpType = "Pad", Input = { "t0" }, Output = { "t1" } };
        node.Attribute.Add(new AttributeProto { Type = AttributeType.String, Name = "mode",
            S = ByteString.CopyFromUtf8(mode.ToString().ToLowerInvariant()) });
        if (opset < 11)
        {
            node.Attribute.Add(new AttributeProto { Name = "pads", Type = AttributeType.Ints, Ints = { Counts } });
            if (mode == BorderMode.Constant)
                node.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeType.Float, F = -.375f });
            return (node, null);
        }
        long[] counts = opset >= 18 ? [1, 1, 2, 0] : Counts;
        var parameters = new List<TensorProto?>
        {
            new() { Name = "pads", DataType = 7, Dims = { counts.Length }, Int64Data = { counts } }
        };
        node.Input.Add("pads");
        if (mode == BorderMode.Constant)
        {
            node.Input.Add("value");
            parameters.Add(new() { Name = "value", DataType = 1, RawData = ByteString.CopyFrom(BitConverter.GetBytes(-.375f)) });
        }
        else if (opset >= 18)
        {
            node.Input.Add("");
            parameters.Add(null);
        }
        if (opset >= 18)
        {
            node.Input.Add("axes");
            parameters.Add(new() { Name = "axes", DataType = 7, Dims = { 2 }, Int64Data = { -1, 2 } });
        }
        return (node, [.. parameters]);
    }
}
