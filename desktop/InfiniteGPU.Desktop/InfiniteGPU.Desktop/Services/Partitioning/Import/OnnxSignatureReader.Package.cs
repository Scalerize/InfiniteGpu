using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Google.Protobuf;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Locate tensor storage without reading inline weights. Only changed length prefixes and tensors are rewritten.</summary>
internal sealed partial class OnnxSignatureReader
{
    private enum Part { Other, Model, Training, Function, Graph, Node, Attribute, Sparse, Tensor, Initializer }

    internal OnnxPackage ReadPackage(long maxBytes, int maxMetadata, List<OnnxExternalTensor>? inspect = null,
        bool stageBands = false)
    {
        token.ThrowIfCancellationRequested();
        if (!source.CanSeek || !source.CanRead || source.Position != 0 || source.Length > maxBytes)
            throw new InvalidDataException("Invalid graph stream.");
        var edits = new List<OnnxEdit>();
        long metadata = 0;
        long bytes = Visit(Part.Model, source.Length, 0);
        if (bytes > maxBytes) throw new InvalidDataException("The graph and its tensors exceed the model size limit.");
        return new(source.Length, bytes, edits);

        long Visit(Part part, long end, int depth)
        {
            if (depth > 100) throw new InvalidDataException("ONNX nesting exceeds the protobuf recursion limit.");
            long start = source.Position, delta = 0;
            while (NextMessage(end, out int field, out long next))
            {
                var nested = Nested(part, field);
                long prefix = LengthPosition, content = source.Position;
                if (nested is Part.Initializer or Part.Tensor)
                {
                    bool external = false, stored = false;
                    while (NextField(next, out int key, out long finish, out ulong? value))
                    {
                        if (key == TensorProto.ExternalDataFieldNumber ||
                            key == TensorProto.DataLocationFieldNumber && value != 0) external = true;
                        if (key is TensorProto.RawDataFieldNumber or TensorProto.Int32DataFieldNumber or
                            TensorProto.Int64DataFieldNumber or TensorProto.FloatDataFieldNumber or
                            TensorProto.DoubleDataFieldNumber or TensorProto.Uint64DataFieldNumber or
                            TensorProto.StringDataFieldNumber) stored = true;
                        Skip(finish);
                    }
                    if (external && stored) throw new InvalidDataException("Mixed inline and external tensor storage.");
                    if (external || nested == Part.Initializer && !stored)
                    {
                        metadata = checked(metadata + next - content);
                        if (metadata > maxMetadata) throw new InvalidDataException("External tensor metadata exceeds the configured limit.");
                        source.Position = content;
                        var raw = GC.AllocateUninitializedArray<byte>(checked((int)(next - content)));
                        source.ReadExactly(raw);
                        var tensor = TensorProto.Parser.ParseFrom(raw);
                        if (external || tensor.DataType != 0 && tensor.DataType != 8 && !tensor.Dims.Contains(0) &&
                            !OnnxExternalTensor.HasData(tensor))
                        {
                            var weight = OnnxExternalTensor.Read(tensor, external, stageBands);
                            if (inspect != null)
                            {
                                if (inspect.Count >= 65536) throw new InvalidDataException("Too many external weights.");
                                inspect.Add(weight);
                            }
                            else
                            {
                                if (weight.Bytes > maxBytes || weight.Bytes > Array.MaxLength)
                                    throw new InvalidDataException("External weight exceeds the model limit.");
                                var header = EmbedHeader(tensor, (int)weight.Bytes);
                                edits.Add(new(prefix, next, header, weight));
                                delta = checked(delta + header.Length + weight.Bytes - (next - prefix));
                            }
                        }
                    }
                }
                else if (nested != Part.Other)
                {
                    int first = edits.Count;
                    long size = Visit(nested, next, depth + 1);
                    if (size != next - content)
                    {
                        var length = VarintBytes(size);
                        edits.Insert(first, new(prefix, content, length, null));
                        delta = checked(delta + length.Length + size - (next - prefix));
                    }
                }
                Skip(next);
            }
            return checked(end - start + delta);
        }
    }

    private static Part Nested(Part parent, int field) => (parent, field) switch
    {
        (Part.Model, ModelProto.GraphFieldNumber) => Part.Graph,
        (Part.Model, ModelProto.FunctionsFieldNumber) => Part.Function,
        (Part.Model, ModelProto.TrainingInfoFieldNumber) => Part.Training,
        (Part.Training, TrainingInfoProto.InitializationFieldNumber or TrainingInfoProto.AlgorithmFieldNumber) => Part.Graph,
        (Part.Function, FunctionProto.NodeFieldNumber) => Part.Node,
        (Part.Function, FunctionProto.AttributeProtoFieldNumber) => Part.Attribute,
        (Part.Graph, GraphProto.NodeFieldNumber) => Part.Node,
        (Part.Graph, GraphProto.InitializerFieldNumber) => Part.Initializer,
        (Part.Graph, GraphProto.SparseInitializerFieldNumber) => Part.Sparse,
        (Part.Node, NodeProto.AttributeFieldNumber) => Part.Attribute,
        (Part.Attribute, AttributeProto.TFieldNumber or AttributeProto.TensorsFieldNumber) => Part.Tensor,
        (Part.Attribute, AttributeProto.SparseTensorFieldNumber or AttributeProto.SparseTensorsFieldNumber) => Part.Sparse,
        (Part.Attribute, AttributeProto.GFieldNumber or AttributeProto.GraphsFieldNumber) => Part.Graph,
        (Part.Sparse, SparseTensorProto.ValuesFieldNumber or SparseTensorProto.IndicesFieldNumber) => Part.Tensor,
        _ => Part.Other
    };

    private static byte[] VarintBytes(long length)
    {
        int value = checked((int)length);
        var buffer = new byte[CodedOutputStream.ComputeLengthSize(value)];
        using var output = new CodedOutputStream(buffer);
        output.WriteLength(value);
        return buffer;
    }

    private static byte[] EmbedHeader(TensorProto tensor, int bytes)
    {
        tensor.ExternalData.Clear();
        tensor.DataLocation = TensorProto.Types.DataLocation.Default;
        int prefix = checked(tensor.CalculateSize() + CodedOutputStream.ComputeTagSize(TensorProto.RawDataFieldNumber)
            + CodedOutputStream.ComputeLengthSize(bytes));
        int size = checked(prefix + bytes);
        byte[] buffer = new byte[checked(CodedOutputStream.ComputeLengthSize(size) + prefix)];
        using var output = new CodedOutputStream(buffer);
        output.WriteLength(size);
        tensor.WriteTo(output);
        output.WriteTag(TensorProto.RawDataFieldNumber, WireFormat.WireType.LengthDelimited);
        output.WriteLength(bytes);
        return buffer;
    }
}
