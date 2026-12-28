using System;
using System.IO;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class OnnxSignatureReader
{
    private enum Part { Other, Model, Training, Function, Graph, Node, Attribute, Sparse, Tensor, Initializer }
    private readonly GraphRequirements _requirements = new();
    internal bool HasArithmetic { get; private set; }

    // Follow the same protobuf containers as external weight inspection. Skip raw tensors,
    // attribute strings and metadata values without materializing any of them.
    private (string? Attribute, long Value, int TensorType) ReadRequirements(Part part, long end, int depth = 0)
    {
        if (depth > 100) throw new InvalidDataException("ONNX nesting exceeds the protobuf recursion limit.");
        if (part == Part.Function) _requirements.Function();
        long start = source.Position;
        string? attribute = null, operation = null;
        string? domain = "";
        long value = 0, outputType = 0, castType = 0;
        int tensorType = 0;
        (long Start, long End) input = default, output = default;
        while (NextField(end, out int field, out long next, out ulong? number))
        {
            if (number.HasValue)
            {
                if (part is Part.Tensor or Part.Initializer && field == TensorProto.DataTypeFieldNumber && number < 32)
                {
                    tensorType = (int)number.Value;
                    _requirements.Type(tensorType);
                }
                if (part == Part.Attribute && field == AttributeProto.IFieldNumber) value = unchecked((long)number.Value);
                continue;
            }

            // Protobuf can serialize the operator and its domain after the operands.
            // Only decode these names if the final operator needs a type witness.
            if (depth == 0 && part == Part.Node && field == NodeProto.InputFieldNumber && input.End == 0)
                input = (source.Position, next);
            else if (depth == 0 && part == Part.Node && field == NodeProto.OutputFieldNumber && output.End == 0)
                output = (source.Position, next);
            else if (part == Part.Node && field == NodeProto.OpTypeFieldNumber) operation = ReadName(next);
            else if (part == Part.Node && field == NodeProto.DomainFieldNumber) domain = ReadDomain(next);
            else if (part == Part.Attribute && field == AttributeProto.NameFieldNumber) attribute = ReadName(next);
            else if (part == Part.Function && field == FunctionProto.OpsetImportFieldNumber) ReadOpset(next);
            else if (Nested(part, field) is var child && child != Part.Other)
            {
                var (name, declared, storage) = ReadRequirements(child, next, depth + 1);
                if (part == Part.Node && name == "output_dtype") outputType = declared;
                if (part == Part.Node && name == "to") castType = declared;
                if (part == Part.Attribute && field == AttributeProto.TFieldNumber ||
                    part == Part.Node && name == "value") tensorType = storage;
            }
            Skip(next);
        }
        if (part == Part.Attribute) _requirements.Attribute(attribute, value);
        // NodeProto.domain can follow op_type and every nested attribute. Preserve
        // protobuf's last-value semantics without buffering any nested messages.
        if (part == Part.Node && operation != null) _requirements.Operator(operation, domain);
        if (part == Part.Node && GraphRequirements.IsQuantizer(operation, domain))
            _requirements.Quantizer(outputType, outputType == 0 ? ReadZeroPoint(start, end) : null, depth != 0);
        if (part == Part.Node && depth == 0 && ImageDecoderPlan.Matches(operation, domain))
            ReadImageNode(start, end, domain!);
        if (depth == 0 && part == Part.Node && operation != null && domain is "" or "ai.onnx" && output.End != 0)
        {
            HasArithmetic |= GraphArithmetic.Measured(operation) || operation == "CumProd";
            if (DenseKernelRequirements.Candidate(operation) && input.End != 0)
                _requirements.Dense.Use(domain, operation, Operand(input), Operand(output));
            else if (operation == "Cast" && DenseKernelRequirements.Relevant(castType))
                _requirements.Dense.Declare(Operand(output), (int)castType);
            else if (operation == "Constant" && DenseKernelRequirements.Relevant(tensorType))
                _requirements.Dense.Declare(Operand(output), tensorType);
        }
        return (attribute, value, tensorType);

        string Operand((long Start, long End) range)
        {
            source.Position = range.Start;
            try { return ReadName(range.End); }
            finally { source.Position = end; }
        }
    }

    // Only the third operand of QuantizeLinear can supply an implicit result
    // type. Skip the other operands and all attribute payloads, in any order.
    private string? ReadZeroPoint(long start, long end)
    {
        int inputs = 0;
        source.Position = start;
        try
        {
            while (NextMessage(end, out int field, out long next))
            {
                if (field == NodeProto.InputFieldNumber && ++inputs == 3) return ReadName(next);
                Skip(next);
            }
            return null;
        }
        finally { source.Position = end; }
    }

    private string? ReadDomain(long end)
    {
        long size = end - source.Position;
        if (size == 0) return "";
        if (size is not (7 or 13) && size != PortableOptimizers.Domain.Length) return null;
        Span<byte> actual = stackalloc byte[(int)size];
        source.ReadExactly(actual);
        if (actual.SequenceEqual("ai.onnx"u8)) return "ai.onnx";
        if (actual.SequenceEqual("com.microsoft"u8)) return "com.microsoft";
        return actual.SequenceEqual("ai.onnx.preview.training"u8) ? PortableOptimizers.Domain : null;
    }

    private void ReadOpset(long end, bool topLevel = false)
    {
        string? domain = "";
        long version = 0;
        while (NextField(end, out int field, out long next, out ulong? number))
        {
            if (number.HasValue)
            {
                if (field == OperatorSetIdProto.VersionFieldNumber) version = unchecked((long)number.Value);
                continue;
            }
            if (field == OperatorSetIdProto.DomainFieldNumber)
                domain = ReadDomain(next);
            Skip(next);
        }
        _requirements.Opset(domain, version, topLevel);
        if (topLevel && domain is "" or "ai.onnx" && !_imageVersions.TryAdd(domain, version))
            _imageVersions[domain] = -1;
    }

    private void ReadMetadataKey(long end)
    {
        while (NextMessage(end, out int field, out long next))
        {
            if (field == StringStringEntryProto.KeyFieldNumber && next - source.Position <= 64)
                _requirements.Metadata(ReadName(next));
            Skip(next);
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
}
