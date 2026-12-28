using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;
using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Conservative scheduling requirements, shared by file inspection and approved in-memory graphs.</summary>
internal sealed class GraphRequirements
{
    internal const string MicrosoftDomain = "com.microsoft";
    internal const long MicrosoftOpset = 1;
    private bool _microsoftImported;
    private int _operators;
    private int _types;
    private bool _integerOperand;
    private bool _integerKernel;
    private bool _cpuOnly;
    private bool _twoBit, _nestedZeroPoint;
    private HashSet<string>? _otherZeroPoints, _quantizers;
    internal DenseKernelRequirements Dense { get; } = new();

    internal KernelProfileDto? Profile
    {
        get
        {
            int required = _operators;
            if (_integerOperand && _integerKernel) required |= KernelProfileDto.SpecializedShapes;
            bool cpu = _cpuOnly || Dense.RequiresExtension() || _twoBit && (_nestedZeroPoint ||
                _quantizers?.Any(name => _otherZeroPoints?.Contains(name) != true) == true);
            if (cpu) required |= KernelProfileDto.SpecializedShapes;
            return required == 0 ? null : new(KernelProfileDto.Revision, required, _types) { CpuOnly = cpu };
        }
    }

    internal void Function() => _operators |= KernelProfileDto.LocalFunctions;

    // ORT checks the imported opset before resolving individual nodes, even for an Identity.
    internal void Opset(string? domain, long version, bool topLevel = false)
    {
        if (domain == MicrosoftDomain)
        {
            if (version != MicrosoftOpset || topLevel && _microsoftImported)
                throw new NotSupportedException("Expected a single com.microsoft opset 1 import.");
            if (topLevel) _microsoftImported = true;
        }
        if (topLevel) Dense.Import(domain, version);
        if (domain is "" or "ai.onnx" && version > KernelRuntimeDto.DesktopOpset) _cpuOnly = true;
    }

    internal void Metadata(string key)
    {
        if (key is OnnxConstraints.Key or OnnxConstraints.RelationsKey)
            _operators |= KernelProfileDto.ShapeConstraints;
    }

    internal void Type(int type, bool port = false)
    {
        if (LowPrecision.IsInternal(type)) _operators |= KernelProfileDto.Quantized;
        if (type is 25 or 26) _twoBit = true;
        // E8M0 Cast is present in the extended CPU library, not the desktop runtime.
        if (type == LowPrecision.ExponentOnly) _cpuOnly = true;
        if (KernelPrecision.IntegerOperand(type)) _integerOperand = true;
        if (type == (int)TensorProto.Types.DataType.Bfloat16) _operators |= KernelProfileDto.BFloat16;
        if (port && KernelProfileDto.CanTransfer(type)) _types |= 1 << type;
    }

    internal void Attribute(string? name, long value)
    {
        if (name is "to" or "dtype" or "output_dtype" or "output_datatype" && value is > 0 and < 32) Type((int)value);
    }

    // ORT 1.24.4 can reprocess a partial output byte when an INT2/UINT2
    // QuantizeLinear channel ends before the next aligned byte. ORT 1.32.0
    // handles this interval in core/util/qmath.h (DEFINE_PAR_QUANT_LINEAR_STD_2BIT_GENERIC).
    // Cast and DequantizeLinear on the very same weights are unaffected.
    internal static bool IsQuantizer(string? name, string? domain) =>
        name == "QuantizeLinear" && domain is "" or "ai.onnx";

    internal void Source(string name, int type)
    {
        Dense.Declare(name, type);
        // A proven ordinary zero point in a mixed model is independent of its
        // two-bit weights. An unresolved lexical operand never proves that.
        if (type is 2 or 3 or 4 or 5 or >= 17 and <= 23)
            (_otherZeroPoints ??= new(StringComparer.Ordinal)).Add(name);
    }

    internal void Quantizer(long outputType, string? zeroPoint, bool nested)
    {
        if (outputType is 25 or 26) _cpuOnly = true;
        if (outputType != 0 || string.IsNullOrEmpty(zeroPoint)) return; // UINT8 by default.
        if (nested) _nestedZeroPoint = true;
        else (_quantizers ??= new(StringComparer.Ordinal)).Add(zeroPoint);
    }

    internal void Operator(string name, string? domain)
    {
        bool standard = domain is "" or "ai.onnx";
        if (standard && KernelPrecision.IntegerKernel(name)) _integerKernel = true;
        if (standard && DenseKernelRequirements.AlwaysCpu(name)) _cpuOnly = true;
        if (PortableOptimizers.Supports(name, domain) || GradientScope.Supports(name, domain))
            _operators |= KernelProfileDto.SpecializedShapes;
        else _operators |= domain == MicrosoftDomain ? MicrosoftFeatures(name) : Flags(name);
    }

    // Admission and capability inspection must recognize exactly the same extension set.
    // A name shared with a standard ONNX operator does not inherit its profile.
    internal static int MicrosoftFeatures(string name) => name switch
    {
        "Attention" or "MultiHeadAttention" or "GroupQueryAttention" => KernelProfileDto.Attention,
        "QAttention" => KernelProfileDto.Attention | KernelProfileDto.Quantized,
        "MatMulNBits" or "DynamicQuantizeMatMul" or "MatMulIntegerToFloat" or
            "QLinearAdd" or "QLinearMul" or "QLinearAveragePool" or "QLinearGlobalAveragePool" or
            "QLinearSoftmax" => KernelProfileDto.Quantized,
        "Gelu" or "BiasGelu" or "FastGelu" or "BiasSoftmax" or "LayerNormalization" or
            "SkipLayerNormalization" or "EmbedLayerNormalization" or "SkipSimplifiedLayerNormalization" or
            "SimplifiedLayerNormalization" or "RotaryEmbedding" or "FusedMatMul" or "FusedConv" or
            "FusedGemm" => KernelProfileDto.SpecializedShapes,
        _ => 0
    };

    private static int Flags(string name) => name switch
    {
        "If" or "Loop" or "Scan" => KernelProfileDto.ControlFlow,
        "SequenceConstruct" or "SequenceEmpty" or "SequenceAt" or "SequenceErase" or "SequenceInsert" or
            "SequenceLength" or "ConcatFromSequence" or "SplitToSequence" or "SequenceMap" or
        "Optional" or "OptionalHasElement" or "OptionalGetElement" => KernelProfileDto.DenseSequences,
        "Attention" or "MultiHeadAttention" or "GroupQueryAttention" => KernelProfileDto.Attention,
        "QAttention" => KernelProfileDto.Attention | KernelProfileDto.Quantized,
        "MatMulNBits" or "QLinearMatMul" or "QLinearConv" or "ConvInteger" or "QLinearAdd" or "QLinearMul" or
            "DynamicQuantizeMatMul" or "MatMulIntegerToFloat" or "QLinearAveragePool" or
            "QLinearGlobalAveragePool" or "QLinearSoftmax" => KernelProfileDto.Quantized,
        "GroupNormalization" or "RMSNormalization" => KernelProfileDto.SpecializedShapes,
        "FusedGemm" or "FusedMatMul" or "FusedConv" or "BiasGelu" or "BiasSoftmax" or
            "SkipLayerNormalization" or "EmbedLayerNormalization" or "SkipSimplifiedLayerNormalization" or
            "DFT" or "STFT" or "GridSample" or "LSTM" or "GRU" or "RNN" or "Einsum" => KernelProfileDto.SpecializedShapes,
        _ => ShapeInference.NumericNames.Contains(name) ? KernelProfileDto.SpecializedShapes : 0
    };

    internal static KernelProfileDto? Inspect(ModelProto model)
    {
        var result = new GraphRequirements();
        foreach (var import in model.OpsetImport) result.Opset(import.Domain, import.Version, topLevel: true);
        foreach (var item in model.MetadataProps) result.Metadata(item.Key);
        foreach (var function in model.Functions)
        {
            result.Function();
            foreach (var import in function.OpsetImport) result.Opset(import.Domain, import.Version);
            foreach (var attribute in function.AttributeProto) InspectAttribute(attribute);
            foreach (var node in function.Node) InspectNode(node);
        }
        foreach (var input in model.Graph.Input)
        {
            InspectPort(input);
            result.Source(input.Name, input.Type?.TensorType?.ElemType ?? input.Type?.SparseTensorType?.ElemType ?? 0);
        }
        foreach (var output in model.Graph.Output)
        {
            InspectPort(output);
            result.Dense.Declare(output.Name, output.Type?.TensorType?.ElemType ?? 0);
        }
        InspectGraph(model.Graph);
        return result.Profile;

        void InspectPort(ValueInfoProto value) =>
            result.Type(value.Type?.TensorType?.ElemType ?? value.Type?.SparseTensorType?.ElemType ?? 0, true);

        void InspectGraph(GraphProto graph)
        {
            bool root = ReferenceEquals(graph, model.Graph);
            foreach (var weight in graph.Initializer) InspectWeight(weight);
            foreach (var sparse in graph.SparseInitializer) if (sparse.Values != null) InspectWeight(sparse.Values);
            foreach (var node in graph.Node) InspectNode(node, root);

            void InspectWeight(TensorProto weight)
            {
                result.Type(weight.DataType);
                if (root) result.Source(weight.Name, weight.DataType);
            }
        }

        void InspectNode(NodeProto node, bool root = false)
        {
            result.Operator(node.OpType, node.Domain);
            if (root && node.Domain is "" or "ai.onnx" && node.Output.Count > 0)
            {
                if (DenseKernelRequirements.Candidate(node.OpType) && node.Input.Count > 0)
                    result.Dense.Use(node.Domain, node.OpType, node.Input[0], node.Output[0]);
                else if (node.OpType == "Cast" && node.Attribute.FirstOrDefault(a => a.Name == "to")?.I is long to &&
                    DenseKernelRequirements.Relevant(to))
                    result.Dense.Declare(node.Output[0], (int)to);
                else if (node.OpType == "Constant" && node.Attribute.FirstOrDefault(a => a.Name == "value")?.T is { } tensor)
                    result.Dense.Declare(node.Output[0], tensor.DataType);
            }
            if (IsQuantizer(node.OpType, node.Domain))
                result.Quantizer(node.Attribute.FirstOrDefault(a => a.Name == "output_dtype")?.I ?? 0,
                    node.Input.Count > 2 ? node.Input[2] : null, !root);
            foreach (var attribute in node.Attribute) InspectAttribute(attribute);
        }

        void InspectAttribute(AttributeProto attribute)
        {
            result.Attribute(attribute.Name, attribute.I);
            if (attribute.T != null) result.Type(attribute.T.DataType);
            foreach (var tensor in attribute.Tensors) result.Type(tensor.DataType);
            if (attribute.SparseTensor != null) result.Type(attribute.SparseTensor.Values?.DataType ?? 0);
            foreach (var sparse in attribute.SparseTensors) result.Type(sparse.Values?.DataType ?? 0);
            if (attribute.G != null) InspectGraph(attribute.G);
            foreach (var graph in attribute.Graphs) InspectGraph(graph);
        }
    }
}
