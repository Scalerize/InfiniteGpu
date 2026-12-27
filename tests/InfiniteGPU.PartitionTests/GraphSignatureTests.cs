using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using Onnx;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class GraphSignatureTests
{
    [Fact]
    public void StandaloneImportRefusesExternalWeightsBeforeUpload()
    {
        var model = Model();
        var weight = new TensorProto { Name = "x", DataLocation = TensorProto.Types.DataLocation.External };
        weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "model.onnx_data" });
        model.Graph.Initializer.Add(weight);
        using var stream = new MemoryStream(model.ToByteArray());
        Assert.Throws<NotSupportedException>(() => new OnnxSignatureReader(stream, default, selfContained: true).Read());
    }

    [Fact]
    public void ReadsOnlyMetadataAndExcludesDenseAndSparseOverridableInitializers()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("images/α", 1, "batch", 64));
        graph.Input.Add(Tensor("bias", 1, 64));
        graph.Input.Add(Tensor("sparse", 1, 64));
        graph.Initializer.Add(new TensorProto { Name = "bias", RawData = ByteString.CopyFrom(new byte[4 * 1024 * 1024]) });
        graph.SparseInitializer.Add(new SparseTensorProto { Values = new TensorProto { Name = "sparse" } });
        graph.Node.Add(Op("Add", ["images/α", "bias"], "result"));
        graph.Output.Add(Tensor("result", 1, "batch", 64));
        using var counting = new CountingStream(model.ToByteArray());
        var (inputs, outputs) = new OnnxSignatureReader(counting, default).Read();
        var input = Assert.Single(inputs);
        Assert.Equal("images/α", input.Name);
        Assert.Equal("float32", input.DataType);
        Assert.Equal([-1L, 64L], Assert.IsType<long[]>(input.Shape));
        var output = Assert.Single(outputs);
        Assert.Equal("result", output.Name);
        Assert.Equal("float32", output.DataType);
        Assert.Equal([-1L, 64L], Assert.IsType<long[]>(output.Shape));
        Assert.InRange(counting.BytesRead, 1, 1024);

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, counting.ToArray());
            var reader = new OnnxParsingService();
            Assert.Equal(JsonSerializer.Serialize(reader.GetInputOutputNames(model)),
                JsonSerializer.Serialize(reader.GetInputOutputNames(path)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TransferablePortsKeepTheirLegacyNamesAndShapesInBothReaders()
    {
        var model = Model();
        var labels = new Dictionary<int, string>
        {
            [1] = "float32", [2] = "uint8", [3] = "int8", [4] = "uint16",
            [5] = "int16", [6] = "int32", [7] = "int64", [9] = "bool",
            [10] = "float16", [11] = "float64", [12] = "uint32", [13] = "uint64", [16] = "bfloat16"
        };
        foreach (var type in labels.Keys)
        {
            Assert.True(KernelProfileDto.CanTransfer(type));
            model.Graph.Input.Add(Tensor($"in{type}", type, "batch", 2));
            model.Graph.Output.Add(Tensor($"out{type}", type));
        }
        var inspected = Parser.GetInputOutputNames(model);
        Assert.Equal(labels.Values, inspected.Inputs.Select(p => p.DataType));
        Assert.Equal(labels.Values, inspected.Outputs.Select(p => p.DataType));
        Assert.All(inspected.Inputs, p => Assert.Equal([-1L, 2L], Assert.IsType<long[]>(p.Shape)));
        Assert.All(inspected.Outputs, p => Assert.Empty(Assert.IsType<long[]>(p.Shape)));
        using var stream = new MemoryStream(model.ToByteArray());
        var json = JsonSerializer.Serialize(new OnnxSignatureReader(stream, default).Read());
        Assert.Equal(json, JsonSerializer.Serialize(inspected));
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<OnnxSignature>(json)));
    }

    [Theory]
    [InlineData(8, "string")]
    [InlineData(14, "complex64")]
    [InlineData(15, "complex128")]
    public void NeitherReaderExposesNonTransferableStringOrComplexPorts(int type, string label)
    {
        Assert.False(KernelProfileDto.CanTransfer(type));
        foreach (bool input in new[] { true, false })
        {
            var model = Model();
            model.Graph.Input.Add(Tensor("data", input ? type : 1, 4));
            model.Graph.Output.Add(Tensor("result", input ? 1 : type, 4));
            Reject(model, label);
        }
    }

    [Theory]
    [InlineData(17, "float8e4m3fn")]
    [InlineData(18, "float8e4m3fnuz")]
    [InlineData(19, "float8e5m2")]
    [InlineData(20, "float8e5m2fnuz")]
    [InlineData(21, "uint4")]
    [InlineData(22, "int4")]
    [InlineData(23, "float4e2m1")]
    [InlineData(24, "float8e8m0")]
    [InlineData(25, "uint2")]
    [InlineData(26, "int2")]
    public void BothReadersRejectCompactPortsOnlyAfterExcludingOverridableWeights(int type, string label)
    {
        Assert.False(KernelProfileDto.CanTransfer(type));
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 4));
        graph.Input.Add(Tensor("weight", type, 4));
        graph.Input.Add(Tensor("sparse", type, 4));
        graph.Output.Add(Tensor("result", 1, 4));
        graph.Node.Add(Op("Identity", ["data"], "result"));
        var weight = new TensorProto
        {
            Name = "weight", DataType = type, Dims = { 4 },
            RawData = ByteString.CopyFrom(new byte[TensorLayout.Bytes(type, 4)])
        };
        graph.Initializer.Add(weight);
        graph.SparseInitializer.Add(new SparseTensorProto
        {
            Dims = { 4 },
            Values = new TensorProto { Name = "sparse", DataType = type, Dims = { 1 }, Int32Data = { 1 } },
            Indices = new TensorProto { DataType = 7, Dims = { 1 }, Int64Data = { 0 } }
        });
        using var stream = new MemoryStream(model.ToByteArray());
        var signature = new OnnxSignatureReader(stream, default).Read();
        Assert.Equal("data", Assert.Single(signature.Inputs).Name);
        Assert.Equal("result", Assert.Single(signature.Outputs).Name);
        Assert.Equal(JsonSerializer.Serialize(signature), JsonSerializer.Serialize(Parser.GetInputOutputNames(model)));
        graph.Initializer.Clear();
        Reject(model, label);
        graph.Initializer.Add(weight);
        graph.Output.Add(Tensor("weight", type, 4));
        Reject(model, label); // Even an initializer must have a supported type when exported.
    }

    private static void Reject(ModelProto model, string label)
    {
        var error = Assert.Throws<UnsupportedOnnxPortException>(() => Parser.GetInputOutputNames(model));
        Assert.Contains(label, error.Message);
        using var stream = new MemoryStream(model.ToByteArray());
        Assert.Equal(error.Message, Assert.Throws<UnsupportedOnnxPortException>(
            () => new OnnxSignatureReader(stream, default).Read()).Message);
    }

    [Fact]
    public void BridgePreservesNamesAndDistinguishesScalarUnknownAndDynamicShapes()
    {
        var model = Model();
        var dynamicAxes = Tensor("values", 7, "batch", 0, -3, 256);
        dynamicAxes.Type.TensorType.Shape.Dim.Add(new TensorShapeProto.Types.Dimension());
        model.Graph.Input.Add(dynamicAxes);
        var unknown = Tensor("unknown", 11);
        unknown.Type.TensorType.Shape = null;
        model.Graph.Input.Add(unknown);
        model.Graph.Input.Add(new ValueInfoProto { Name = "untyped" });
        model.Graph.Input.Add(new ValueInfoProto
        {
            Name = "sequence", Type = new TypeProto { SequenceType = new TypeProto.Types.Sequence() }
        });
        model.Graph.Output.Add(Tensor("scalar", 9));
        model.Graph.Output.Add(new ValueInfoProto
        {
            Name = "sparse", Type = new TypeProto
            {
                SparseTensorType = new TypeProto.Types.SparseTensor
                {
                    ElemType = 16, Shape = Tensor("s", 16, "batch", 512).Type.TensorType.Shape
                }
            }
        });

        using var stream = new MemoryStream(model.ToByteArray());
        var signature = new OnnxSignatureReader(stream, default).Read();
        var json = JsonSerializer.Serialize(signature);
        Assert.Equal(JsonSerializer.Serialize(Parser.GetInputOutputNames(model)), json);
        var expected = JsonNode.Parse("""
            {
              "inputs": [
                {"name":"values","dataType":"int64","shape":[-1,0,-1,256,-1]},
                {"name":"unknown","dataType":"float64"},
                {"name":"untyped"},
                {"name":"sequence"}
              ],
              "outputs": [
                {"name":"scalar","dataType":"bool","shape":[]},
                {"name":"sparse","dataType":"bfloat16","shape":[-1,512]}
              ],
              "kernelProfile":{"version":1,"operators":2,"types":68224}
            }
            """);
        Assert.True(JsonNode.DeepEquals(expected, JsonSerializer.SerializeToNode(signature)), json);
    }

    [Fact]
    public void IncompleteOrOversizedMetadataRetainsThePortWithoutGuessingItsShape()
    {
        var model = Model();
        model.Graph.Input.Add(Tensor("future", 999, 4));
        model.Graph.Input.Add(Tensor("wide", 1, 1L << 53));
        model.Graph.Input.Add(Tensor("rank", 10, Enumerable.Repeat<object>(1, 17).ToArray()));
        model.Graph.Output.Add(Tensor("output", 2, new string('b', 64 * 1024), 3));
        using var stream = new CountingStream(model.ToByteArray());
        var signature = new OnnxSignatureReader(stream, default).Read();
        Assert.Equal(JsonSerializer.Serialize(Parser.GetInputOutputNames(model)), JsonSerializer.Serialize(signature));
        Assert.Null(signature.Inputs[0].DataType);
        Assert.Equal([4L], Assert.IsType<long[]>(signature.Inputs[0].Shape));
        Assert.Null(signature.Inputs[1].Shape);
        Assert.Null(signature.Inputs[2].Shape);
        Assert.Equal("float16", signature.Inputs[2].DataType);
        Assert.Equal("uint8", signature.Outputs[0].DataType);
        Assert.Equal([-1L, 3L], Assert.IsType<long[]>(signature.Outputs[0].Shape));
        Assert.InRange(stream.BytesRead, 1, 1024);
    }

    [Theory]
    [InlineData("")]
    [InlineData("3A05")]
    [InlineData("3A025A04")]
    [InlineData("3A045A020A01")]
    [InlineData("3A02FFFF")]
    [InlineData("3A09000000000000000000")]
    [InlineData("3AFFFFFFFFFFFFFFFFFF02")]
    [InlineData("3A085A0612040A020880")]
    [InlineData("3A0C5A0A12080A0612040A020880")]
    public void InvalidNestedLengthsAndVarintsFailClosed(string hex)
    {
        using var stream = new MemoryStream(Convert.FromHexString(hex));
        Assert.Throws<InvalidDataException>(() => new OnnxSignatureReader(stream, default).Read());
    }

    [Fact]
    public void RejectsExcessiveNamesAndHonoursCancellation()
    {
        var m = Model();
        m.Graph.Input.Add(Tensor(new string('x', 4097), 1, 1));
        using var input = new MemoryStream(m.ToByteArray());
        Assert.Throws<OperationCanceledException>(() => new OnnxSignatureReader(input, new CancellationToken(true)).Read());
        Assert.Throws<InvalidDataException>(() => new OnnxSignatureReader(input, default).Read());
    }

    private sealed class CountingStream(byte[] data) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }

        public override int ReadByte()
        {
            BytesRead++;
            return base.ReadByte();
        }

        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);
            BytesRead += read;
            return read;
        }
    }
}
