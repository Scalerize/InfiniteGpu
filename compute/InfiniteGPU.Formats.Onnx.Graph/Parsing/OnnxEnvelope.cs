using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>
/// Parse only the supported inference envelope. Bound metadata and collections before allocating
/// protobuf objects and borrow raw initializer bytes only when the caller owns immutable storage.
/// </summary>
internal sealed class OnnxEnvelope(bool borrowRawData, bool packageProvided, CancellationToken token,
    bool optimizer = false, int privateInputs = 0)
{
    internal const int MaxEndpoints = 4096;
    internal const int MaxNameBytes = 4096;
    internal const int MaxDeclarationBytes = 32 * 1024;
    internal const int MaxInputMetadataBytes = 4 * 1024 * 1024;
    private const int MaxGraphDepth = 8;
    internal const int MaxNodes = 65536;
    private const int MaxMetadataBytes = 32 * 1024 * 1024;
    private const int MaxTypedBytes = 64 * 1024 * 1024;
    internal const int MaxCompilationHeaderBytes = OnnxPackageDto.MaxGraphBytes;
    private int _metadata, _typed, _nodes, _messages, _fields, _dimensions, _connections;
    internal bool Normalized { get; private set; }
    // The bundled NodeProto predates the IR 10 overload field (8). It still preserves unknown fields.
    private readonly Dictionary<NodeProto, string> _overloads = new(ReferenceEqualityComparer.Instance);

    internal ModelProto Read(byte[] bytes)
    {
        token.ThrowIfCancellationRequested();
        if (bytes is not { Length: > 0 }) throw OnnxFields.Malformed();
        var model = Read<ModelProto>(bytes);
        if (model.Graph is null || model.IrVersion < 3 || model.OpsetImport.Count == 0)
            throw new NotSupportedException("Export a self-contained ONNX inference graph with explicit operator versions.");
        if (model.IrVersion == 3)
        {
            LegacyInitializers.Normalize(model, token);
            Normalized = true;
        }
        foreach (var item in model.MetadataProps)
            if (item.Key.Equals("ort_config", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Execution settings cannot be supplied by a model.");
        if (model.Functions.Count > 0)
        {
            LocalFunctions.Expand(model, _overloads, token);
            Normalized = true;
        }
        else if (_overloads.Count > 0) throw OnnxFields.Malformed();
        if (StaticBranches.Lower(model, token)) Normalized = true;
        if (DenseSequences.Lower(model, token)) Normalized = true;
        if (!optimizer && DenseContainers.Lower(model, token)) Normalized = true;
        if (!optimizer && model.Graph.ValueInfo.Any(v => v.Type?.OptionalType != null || v.Type?.SequenceType != null))
            throw new NotSupportedException("A container cannot survive conversion to a dense graph.");
        return model;
    }

    private T Read<T>(ReadOnlyMemory<byte> data, int depth = 0, bool packageWeight = false) where T : IMessage, new()
    {
        if (depth > MaxGraphDepth || ++_messages > 400000) throw Limits();
        var message = new T();
        var cursor = new OnnxFields(data);
        ulong singletons = 0;
        while (cursor.Next())
        {
            if (++_fields > 2000000) throw Limits();
            if ((_fields & 255) == 0) token.ThrowIfCancellationRequested();
            int number = cursor.Number;
            var body = cursor.Payload;
            if (IsSingular(message, number))
            {
                ulong mask = 1UL << number;
                if ((singletons & mask) != 0) throw OnnxFields.Malformed();
                singletons |= mask;
            }
            switch (message)
            {
                case ModelProto model:
                    if (number == ModelProto.GraphFieldNumber)
                    {
                        model.Graph = Read<GraphProto>(Embedded(cursor));
                        continue;
                    }
                    if (number == ModelProto.FunctionsFieldNumber)
                    {
                        if (model.Functions.Count >= 1024) throw Limits();
                        model.Functions.Add(Read<FunctionProto>(Embedded(cursor), depth));
                        continue;
                    }
                    if (number is ModelProto.TrainingInfoFieldNumber or 26)
                        throw new NotSupportedException("Remove training and device configuration from the inference graph.");
                    if (number == ModelProto.OpsetImportFieldNumber && model.OpsetImport.Count >= 128) throw Limits();
                    break;
                case FunctionProto function:
                    switch (number)
                    {
                        case FunctionProto.NodeFieldNumber:
                            if (++_nodes > MaxNodes) throw Limits();
                            function.Node.Add(Read<NodeProto>(Embedded(cursor), depth));
                            continue;
                        case FunctionProto.AttributeFieldNumber:
                            // Field 6 is a string in the ONNX IR. The older generated client
                            // represents it as an AttributeProto. Keep its name only until inlining.
                            if (function.Attribute.Count >= 256 || body.Length > MaxNameBytes) throw Limits();
                            function.Attribute.Add(new AttributeProto
                            {
                                Name = new System.Text.UTF8Encoding(false, true).GetString(Embedded(cursor).Span)
                            });
                            continue;
                        case FunctionProto.AttributeProtoFieldNumber:
                            if (function.AttributeProto.Count >= 256) throw Limits();
                            function.AttributeProto.Add(Read<AttributeProto>(Embedded(cursor), depth));
                            continue;
                        case FunctionProto.ValueInfoFieldNumber:
                            if (body.Length > MaxDeclarationBytes || function.ValueInfo.Count >= MaxNodes) throw Limits();
                            _dimensions += CheckDeclaration(Embedded(cursor), optimizer);
                            if (_dimensions > 1000000) throw Limits();
                            break;
                        default:
                            if (body.Length > MaxNameBytes || function.Input.Count > MaxEndpoints ||
                                function.Output.Count > MaxEndpoints || function.Attribute.Count > 256 ||
                                function.OpsetImport.Count > 128) throw Limits();
                            break;
                    }
                    break;
                case GraphProto graph:
                    switch (number)
                    {
                        case GraphProto.NodeFieldNumber:
                            if (++_nodes > MaxNodes) throw Limits();
                            graph.Node.Add(Read<NodeProto>(Embedded(cursor), depth));
                            continue;
                        case GraphProto.InitializerFieldNumber:
                            if (graph.Initializer.Count >= MaxNodes) throw Limits();
                            graph.Initializer.Add(Read<TensorProto>(Embedded(cursor), depth, depth == 0 && packageProvided));
                            continue;
                        case GraphProto.SparseInitializerFieldNumber:
                            if (graph.SparseInitializer.Count >= MaxNodes) throw Limits();
                            graph.SparseInitializer.Add(Read<SparseTensorProto>(Embedded(cursor), depth));
                            continue;
                        case GraphProto.InputFieldNumber or GraphProto.OutputFieldNumber or GraphProto.ValueInfoFieldNumber:
                            int maxInputs = depth == 0 ? Math.Min(FrozenWeightPorts.MaxInputs,
                                MaxEndpoints + Math.Clamp(privateInputs, 0, FrozenWeightPorts.MaxInputs)) : MaxEndpoints;
                            if (body.Length > MaxDeclarationBytes || graph.Input.Count >= maxInputs && number == GraphProto.InputFieldNumber ||
                                graph.Output.Count >= MaxEndpoints && number == GraphProto.OutputFieldNumber ||
                                graph.ValueInfo.Count >= 131072 && number == GraphProto.ValueInfoFieldNumber)
                                throw Limits();
                            _dimensions += CheckDeclaration(Embedded(cursor), optimizer,
                                !optimizer && depth == 0 && number == GraphProto.ValueInfoFieldNumber);
                            if (_dimensions > 1000000) throw Limits();
                            break;
                    }
                    break;
                case NodeProto node:
                    if (number == 8)
                    {
                        if (body.Length > MaxNameBytes) throw Limits();
                        string name = new System.Text.UTF8Encoding(false, true).GetString(Embedded(cursor).Span);
                        if (name.Length > 0) _overloads.Add(node, name);
                        continue;
                    }
                    if (number == NodeProto.AttributeFieldNumber)
                    {
                        if (node.Attribute.Count >= 256) throw Limits();
                        node.Attribute.Add(Read<AttributeProto>(Embedded(cursor), depth));
                        continue;
                    }
                    if (number is NodeProto.InputFieldNumber or NodeProto.OutputFieldNumber && ++_connections > 524288)
                        throw Limits();
                    if (number == NodeProto.InputFieldNumber && node.Input.Count >= MaxEndpoints ||
                        number == NodeProto.OutputFieldNumber && node.Output.Count >= MaxEndpoints || number == 10 ||
                        (number != NodeProto.DocStringFieldNumber && body.Length > MaxNameBytes)) throw Limits();
                    break;
                case AttributeProto a:
                    switch (number)
                    {
                        case AttributeProto.TFieldNumber: a.T = Read<TensorProto>(Embedded(cursor), depth); continue;
                        case AttributeProto.TensorsFieldNumber: a.Tensors.Add(Read<TensorProto>(Embedded(cursor), depth)); continue;
                        case AttributeProto.GFieldNumber: a.G = Read<GraphProto>(Embedded(cursor), depth + 1); continue;
                        case AttributeProto.GraphsFieldNumber: a.Graphs.Add(Read<GraphProto>(Embedded(cursor), depth + 1)); continue;
                        case AttributeProto.SparseTensorFieldNumber:
                            a.SparseTensor = Read<SparseTensorProto>(Embedded(cursor), depth); continue;
                        case AttributeProto.SparseTensorsFieldNumber:
                            a.SparseTensors.Add(Read<SparseTensorProto>(Embedded(cursor), depth)); continue;
                    }
                    if (body.Length > 1 << 20 || a.Ints.Count > 65536 || a.Floats.Count > 65536) throw Limits();
                    break;
                case SparseTensorProto sparse:
                    if (number == SparseTensorProto.ValuesFieldNumber)
                    {
                        sparse.Values = Read<TensorProto>(Embedded(cursor), depth);
                        continue;
                    }
                    if (number == SparseTensorProto.IndicesFieldNumber)
                    {
                        sparse.Indices = Read<TensorProto>(Embedded(cursor), depth);
                        continue;
                    }
                    if (number == SparseTensorProto.DimsFieldNumber && (body.Length > 2560 || sparse.Dims.Count >= 256)) throw Limits();
                    break;
                case TensorProto tensor:
                    switch (number)
                    {
                        case TensorProto.ExternalDataFieldNumber when !packageWeight:
                        case TensorProto.SegmentFieldNumber:
                            throw new NotSupportedException("Shared inference graphs cannot refer to external or segmented weights.");
                        case TensorProto.StringDataFieldNumber:
                            throw new NotSupportedException("Strings have no fixed-width tensor representation.");
                        case TensorProto.RawDataFieldNumber:
                            var raw = Embedded(cursor);
                            tensor.RawData = borrowRawData ? UnsafeByteOperations.UnsafeWrap(raw) : ByteString.CopyFrom(raw.Span);
                            continue;
                        case TensorProto.DimsFieldNumber:
                            if (body.Length > 2560 || tensor.Dims.Count >= 256) throw Limits();
                            break;
                        case TensorProto.NameFieldNumber when body.Length > MaxNameBytes:
                            throw Limits();
                        case TensorProto.FloatDataFieldNumber or TensorProto.Int32DataFieldNumber or TensorProto.Int64DataFieldNumber
                            or TensorProto.DoubleDataFieldNumber or TensorProto.Uint64DataFieldNumber:
                            // Even single-byte varints can inflate to eight bytes in the decoded collection.
                            long charge = number is TensorProto.FloatDataFieldNumber or TensorProto.DoubleDataFieldNumber
                                ? body.Length : (long)body.Length * (number == TensorProto.Int32DataFieldNumber ? 4 : 8);
                            if (charge > MaxTypedBytes - _typed) throw Limits();
                            _typed += (int)charge;
                            tensor.MergeFrom(cursor.Encoded);
                            continue;
                    }
                    break;
            }
            if (body.Length > 1 << 20 || cursor.Encoded.Length > MaxMetadataBytes - _metadata) throw Limits();
            _metadata += cursor.Encoded.Length;
            message.MergeFrom(cursor.Encoded);
            if (message is TensorProto { Dims.Count: > 256 } or SparseTensorProto { Dims.Count: > 256 })
                throw Limits();
        }
        if (message is TensorProto t && !packageWeight && t.DataLocation != TensorProto.Types.DataLocation.Default)
            throw new NotSupportedException("External tensor data cannot be used on a provider.");
        if (message is SparseTensorProto dataTensor)
            Normalized |= SparseTensorData.ValidateAndNormalize(dataTensor, token);
        return message;
    }

    internal static int CheckDeclaration(ReadOnlyMemory<byte> bytes, bool optimizer = false,
        bool internalValue = false)
    {
        var info = new OnnxFields(bytes);
        int rank = 0;
        bool typeSeen = false;
        while (info.Next())
        {
            if (info.Number == ValueInfoProto.NameFieldNumber && info.Payload.Length > MaxNameBytes) throw Limits();
            if (info.Number != ValueInfoProto.TypeFieldNumber) continue;
            if (typeSeen) throw OnnxFields.Malformed();
            typeSeen = true;
            var type = new OnnxFields(Embedded(info));
            while (type.Next())
            {
                if ((optimizer || internalValue) && type.Number == TypeProto.SequenceTypeFieldNumber ||
                    internalValue && type.Number == TypeProto.OptionalTypeFieldNumber)
                {
                    // ORT optimizers and internal, statically erased containers may hold one dense level.
                    // Both container encodings use field 1 for the element type.
                    var container = new OnnxFields(Embedded(type));
                    if (!container.Next() || container.Number != TypeProto.Types.Sequence.ElemTypeFieldNumber)
                        throw OnnxFields.Malformed();
                    var element = new OnnxFields(Embedded(container));
                    if (!element.Next() || element.Number != TypeProto.TensorTypeFieldNumber || container.Next())
                        throw OnnxFields.Malformed();
                    rank += TensorRank(Embedded(element));
                    if (rank > 256 || element.Next()) throw OnnxFields.Malformed();
                    continue;
                }
                if (type.Number is 4 or 5 or 8 or 9)
                    throw new NotSupportedException("Only dense tensor declarations can be shared.");
                if (type.Number != TypeProto.TensorTypeFieldNumber) continue;
                rank += TensorRank(Embedded(type));
                if (rank > 256) throw Limits();
            }
        }
        return rank;
    }

    private static int TensorRank(ReadOnlyMemory<byte> data)
    {
        int rank = 0;
        var tensor = new OnnxFields(data);
        while (tensor.Next())
        {
            if (tensor.Number != TypeProto.Types.Tensor.ShapeFieldNumber) continue;
            var shape = new OnnxFields(Embedded(tensor));
            while (shape.Next())
                if (shape.Number == TensorShapeProto.DimFieldNumber && ++rank > 256) throw Limits();
        }
        return rank;
    }

    private static ReadOnlyMemory<byte> Embedded(OnnxFields cursor) =>
        (cursor.Tag & 7) == 2 ? cursor.Payload : throw OnnxFields.Malformed();

    private static bool IsSingular(IMessage message, int field) => message switch
    {
        ModelProto => field is 1 or 2 or 3 or 4 or 5 or 6 or 7,
        GraphProto => field is 2 or 10,
        NodeProto => field is 3 or 4 or 6 or 7 or 8,
        TensorProto => field is 2 or 3 or 8 or 9 or 12 or 14,
        SparseTensorProto => field is 1 or 2,
        AttributeProto => field is 1 or 2 or 3 or 4 or 5 or 6 or 13 or 14 or 20 or 21 or 22,
        _ => false
    };

    internal static NotSupportedException Limits() => new("ONNX metadata, nesting or collection exceeds local admission limits.");
}
