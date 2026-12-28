using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

public sealed class UnsupportedOnnxPortException(string dataType) : NotSupportedException(
    $"This model uses {dataType} on an ONNX input or output. " + TensorPorts.Guidance);

public sealed record OnnxSignature(IReadOnlyList<OnnxPort> Inputs, IReadOnlyList<OnnxPort> Outputs)
{
    [JsonPropertyName("inputs")]
    public IReadOnlyList<OnnxPort> Inputs { get; init; } = PublicPorts(Inputs);
    [JsonPropertyName("outputs")]
    public IReadOnlyList<OnnxPort> Outputs { get; init; } = PublicPorts(Outputs);
    [JsonPropertyName("parameters"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Parameters { get; init; }
    [JsonPropertyName("kernelProfile"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KernelProfileDto? KernelProfile { get; init; }

    // Both readers have removed dense and sparse initializers from the list of inputs.
    // Preserve legacy signatures with unknown metadata, including untyped ports.
    private static IReadOnlyList<OnnxPort> PublicPorts(IReadOnlyList<OnnxPort> ports)
    {
        foreach (var port in ports)
            if (!TensorPorts.CanDescribe(port.DataType))
                throw new UnsupportedOnnxPortException(port.DataType!);
        return ports;
    }
}

public sealed record OnnxPort(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("dataType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DataType,
    [property: JsonPropertyName("shape"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long[]? Shape)
{
    // Keep metadata representable both by the browser and the model-inspection API.
    internal const int MaxRank = 16;
    [JsonPropertyName("shared"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; init; }
    [JsonPropertyName("encodedImage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EncodedImage { get; init; }

    internal OnnxPort DescribeImage(IReadOnlySet<string>? streams) =>
        streams?.Contains(Name) == true && OnnxImageInput.IsVector(DataType, Shape)
            ? this with { EncodedImage = true } : this;
    internal const long MaxSafeDimension = 9_007_199_254_740_991L;

    internal static string? ElementName(int type) => (TensorProto.Types.DataType)type switch
    {
        TensorProto.Types.DataType.Undefined => null,
        TensorProto.Types.DataType.Float => "float32",
        TensorProto.Types.DataType.Double => "float64",
        // The generated protobuf enum ends at E8M0. ScalarType also follows
        // TensorProto.DataType ordinals, including UINT2 and INT2.
        var element => (Enum.GetName(element) ?? Enum.GetName((ScalarType)type))?.ToLowerInvariant()
    };

    internal static OnnxPort From(ValueInfoProto value)
    {
        var type = value.Type;
        var dense = type?.TensorType;
        var sparse = type?.SparseTensorType;
        var element = ElementName(dense?.ElemType ?? sparse?.ElemType ?? 0);
        var dimensions = (dense?.Shape ?? sparse?.Shape)?.Dim;
        if (dimensions == null || dimensions.Count > MaxRank)
            return new OnnxPort(value.Name, element, null);
        var shape = new long[dimensions.Count];
        for (var i = 0; i < shape.Length; i++)
        {
            var dim = dimensions[i];
            if (dim.DimValue > MaxSafeDimension) return new OnnxPort(value.Name, element, null);
            shape[i] = dim.HasDimValue && dim.DimValue >= 0 ? dim.DimValue : -1;
        }
        return new OnnxPort(value.Name, element, shape);
    }
}

public class OnnxParsingService
{
    public ModelProto Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0) throw new ArgumentException("Empty ONNX model.", nameof(data));
        try
        {
            return new OnnxEnvelope(false, false, default).Read(data);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new InvalidOperationException("Invalid ONNX protobuf format.", ex);
        }
    }

    // The compiler owns the source bytes for the duration of enumeration. No mutable
    // protobuf object bearing a borrowed weight escapes this path.
    internal ModelProto ReadForCompilation(byte[] data, bool packageProvided, CancellationToken token) =>
        ReadForCompilation(data, packageProvided, token, out _);

    internal ModelProto ReadForCompilation(byte[] data, bool packageProvided, CancellationToken token,
        out bool normalized)
    {
        var reader = new OnnxEnvelope(true, packageProvided, token);
        var model = reader.Read(data);
        normalized = reader.Normalized;
        return model;
    }

    public byte[] Serialize(ModelProto model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.ToByteArray();
    }

    public ModelProto CreateSubModel(ModelProto originalModel, PartitionNode partition)
    {
        ArgumentNullException.ThrowIfNull(originalModel);
        ArgumentNullException.ThrowIfNull(partition);
        if (partition.Analysis is not { } analysis || !ReferenceEquals(analysis.OriginalModel, originalModel))
            throw new ArgumentException("Use a partition produced for this model by OnnxPartitionerService.", nameof(partition));
        // Preserve the public method's independent mutable result. The streaming writer below
        // serializes immediately and can safely reuse immutable protobuf fields.
        return CreateView(partition, default).Clone();
    }

    internal static ModelProto CreateView(PartitionNode stage, CancellationToken token)
    {
        var analysis = stage.Analysis!;
        var source = analysis.Model.Graph;
        var model = analysis.CreateHeader();
        var graph = model.Graph = analysis.CreateGraph(stage.Id);
        var exported = new HashSet<string>(stage.OutputNames, StringComparer.Ordinal);
        foreach (var name in stage.InputNames) graph.Input.Add(analysis[name].Declaration);
        foreach (var name in stage.OutputNames) graph.Output.Add(analysis[name].Declaration);

        foreach (int index in stage.NodeIndices)
        {
            token.ThrowIfCancellationRequested();
            var node = source.Node[index];
            graph.Node.Add(node);
            foreach (var output in node.Output)
                if (output.Length != 0 && !exported.Contains(output))
                    graph.ValueInfo.Add(analysis[output].Declaration);
        }
        foreach (var key in stage.WeightNames)
        {
            token.ThrowIfCancellationRequested();
            var value = analysis[key];
            if (value.Dense != null) graph.Initializer.Add(analysis.Weights.Materialize(value.Dense, token));
            else if (value.Sparse != null) graph.SparseInitializer.Add(value.Sparse);
            else throw new InvalidOperationException("Unknown stage initializer.");
        }
        return model;
    }

    public OnnxSignature GetInputOutputNames(ModelProto model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var graph = model.Graph ?? throw new InvalidOperationException("Missing ONNX graph.");
        var weights = new HashSet<string>(graph.Initializer.Select(t => t.Name), StringComparer.Ordinal);
        foreach (var sparse in graph.SparseInitializer)
            if (sparse.Values != null) weights.Add(sparse.Values.Name);
        var streams = graph.Node.Any(ImageDecoderPlan.Matches) ? ImageDecoderPlan.Inspect(model, default) : null;
        return new OnnxSignature(
            graph.Input.Where(v => v.Name.Length > 0 && !weights.Contains(v.Name))
                .Select(v => OnnxPort.From(v).DescribeImage(streams)).ToArray(),
            graph.Output.Where(v => v.Name.Length > 0).Select(OnnxPort.From).ToArray())
            { KernelProfile = GraphArithmetic.Inspect(model, GraphRequirements.Inspect(model), default) };
    }

    public OnnxSignature GetInputOutputNames(string path, CancellationToken token = default,
        bool selfContained = false, bool listParameters = false, bool training = false)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.RandomAccess);
        var reader = new OnnxSignatureReader(stream, token, selfContained);
        var signature = reader.Read(listParameters, training);
        return training || listParameters || !reader.HasArithmetic
            ? signature : GraphArithmetic.Inspect(stream, signature, token);
    }
}
