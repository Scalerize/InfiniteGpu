using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Portable expressions for standard operators. Expose every temporary to
/// ordinary scheduling, shape verification and memory accounting.</summary>
internal static class PortableOperators
{
    internal static bool IsCandidate(NodeProto op) => op.OpType switch
    {
        "GRU" or "LSTM" or "RNN" => op.Attribute.Any(a => a.Name == "layout" && a.I == 1),
        "Attention" => op.Input.Count > 3 || op.Output.Count > 3,
        "ConvInteger" => op.Input is [_, _, _, { Length: > 0 }],
        "DFT" or "STFT" or "BitCast" or "LpNormalization" or "TensorScatter" or "TopK" or "Bernoulli" or "Pow" => true,
        _ => PortableOpset.Candidate(op.OpType)
    };

    internal static bool TryExpand(NodeProto node, LibrarySchema schema, KernelTypes types,
        KernelPrecision precision, GraphNames names, List<NodeProto> nodes, long version)
    {
        if (schema is not { Domain: "", Deprecated: false, WritesState: false } || !IsCandidate(node)) return false;
        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        switch (schema.Name)
        {
            case "DFT" or "STFT" when schema.Since >= 17:
                return PortableSpectra.Expand(node, schema, types, precision, names, nodes, version);
            case "Attention" when schema.Since is 23 or 24:
                return PortableAttention.Expand(node, types, names, nodes, padShortMasks: schema.Since == 24);
            case "Pow" when schema.Since >= 12:
                return PortablePowers.Expand(node, schema, types, precision, names, nodes);
            case "ConvInteger" when schema.Since == 10:
                return PortableIntegerConvolution.Expand(node, schema, types, precision, names, nodes);
            case "Bernoulli" when schema.Since is 15 or 22:
                return PortableSampling.Bernoulli(node, types, names, nodes);
            case "GRU" or "LSTM" or "RNN" when schema.Since >= 14:
                SequenceFirst(node, names, nodes);
                return true;
            // The wire and the dense bool reader admit only 0 and 1. Their bytes are
            // identical to an integer cast, including the sign bit of int8.
            case "BitCast" when schema.Since == 26 && types.Resolve(node.Input[0]) == (int)ScalarType.Bool &&
                    node.Attribute is [{ Name: "to", Type: AttributeProto.Types.AttributeType.Int, HasI: true, I: 2 or 3 or 9 } to]:
                nodes.Add(PortableKernels.Cast(node.Domain, node.Input[0], node.Output[0], (int)to.I));
                return true;
            case "TensorScatter" when schema.Since == 24:
                return PortableTensorScatter.Expand(node, types, names, nodes);
            case "TopK" when version >= 18 && types.Resolve(node.Input[0]) == (int)ScalarType.UInt64 &&
                    !precision.HasCpu(schema, "T", ScalarType.UInt64) && precision.HasCpu(schema, "T", ScalarType.Int64):
                UnsignedOrder(node, names, nodes);
                return true;
            case "LpNormalization" when version >= 13:
                var type = (ScalarType)types.Resolve(node.Input[0]);
                if (type is not (ScalarType.Float16 or ScalarType.Float32 or ScalarType.Float64 or ScalarType.BFloat16) ||
                    type == ScalarType.BFloat16 && schema.Since < 22 || precision.HasCpu(schema, "T", type)) return false;
                Normalize(node, type, names, nodes, version);
                return true;
            default:
                return false;
        }
    }

    // TopK compares signed 64-bit keys on the CPU. Flipping the sign bit maps the
    // full unsigned order onto the signed order, including ties above 2^53.
    // The ONNX fixed-width casts preserve all bits. Indices never leave the kernel.
    private static void UnsignedOrder(NodeProto op, GraphNames names, List<NodeProto> nodes)
    {
        const int signed = (int)ScalarType.Int64;
        string mask = names.NewNode("sign");
        nodes.Add(new NodeProto
        {
            Domain = op.Domain, OpType = "Constant", Output = { mask },
            Attribute =
            {
                new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor,
                    T = new TensorProto { DataType = signed, Int64Data = { long.MinValue } } }
            }
        });
        string raw = names.NewCast();
        nodes.Add(PortableKernels.Cast(op.Domain, op.Input[0], raw, signed));
        var sort = op.Clone();
        sort.Input[0] = Toggle(raw);
        sort.Output[0] = names.NewNode("keys");
        nodes.Add(sort);
        nodes.Add(PortableKernels.Cast(op.Domain, Toggle(sort.Output[0]), op.Output[0], (int)ScalarType.UInt64));

        string Toggle(string input)
        {
            string key = names.NewNode("order");
            nodes.Add(new NodeProto
            {
                Domain = op.Domain, OpType = "BitwiseXor", Input = { input, mask }, Output = { key }
            });
            return key;
        }
    }

    private static void SequenceFirst(NodeProto source, GraphNames names, List<NodeProto> nodes)
    {
        // ONNX layout=1 changes X, initial_h, initial_c, Y, Y_h and Y_c.
        // W, R, B, sequence_lens and the optional LSTM peepholes keep their layout.
        var op = source.Clone();
        var layout = op.Attribute.Single(a => a.Name == "layout");
        if (layout.Type != AttributeProto.Types.AttributeType.Int) throw OnnxFields.Malformed();
        layout.I = 0;
        TransposeInput(0);
        TransposeInput(5);
        if (op.OpType == "LSTM") TransposeInput(6);
        nodes.Add(op);
        for (int i = 0; i < op.Output.Count; ++i)
        {
            string target = op.Output[i];
            if (target.Length == 0) continue;
            op.Output[i] = names.NewNode("layout");
            Transpose(op.Output[i], target, i == 0 ? [2, 0, 1, 3] : [1, 0, 2]);
        }

        void TransposeInput(int index)
        {
            if (index >= op.Input.Count || op.Input[index].Length == 0) return;
            string temp = names.NewNode("layout");
            Transpose(op.Input[index], temp, [1, 0, 2]);
            op.Input[index] = temp;
        }

        void Transpose(string input, string output, long[] permutation) => nodes.Add(new NodeProto
        {
            Domain = source.Domain, OpType = "Transpose", Input = { input }, Output = { output },
            Attribute = { new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { permutation } } }
        });
    }

    private static void Normalize(NodeProto op, ScalarType type, GraphNames names, List<NodeProto> nodes, long version)
    {
        long axis = -1, order = 2;
        foreach (var attribute in op.Attribute)
        {
            if (attribute.Type != AttributeProto.Types.AttributeType.Int) throw OnnxFields.Malformed();
            switch (attribute.Name)
            {
                case "axis": axis = attribute.I; break;
                case "p": order = attribute.I; break;
                default: throw OnnxFields.Malformed();
            }
        }
        if (order is not (1 or 2)) throw OnnxFields.Malformed();
        string input = op.Input[0], output = op.Output[0];
        bool promote = type is ScalarType.BFloat16 or ScalarType.Float16;
        if (promote)
        {
            input = names.NewCast();
            nodes.Add(PortableKernels.Cast(op.Domain, op.Input[0], input, (int)ScalarType.Float32));
            output = names.NewCast();
        }

        string norm = names.NewNode("norm");
        var reduction = Node(order == 1 ? "ReduceL1" : "ReduceL2", norm, input);
        var axes = new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints, Ints = { axis } };
        if (version < 18) reduction.Attribute.Add(axes);
        else
        {
            axes.Name = "value_ints";
            string dimension = names.NewNode("axis");
            NodeProto constant = Node("Constant", dimension);
            constant.Attribute.Add(axes);
            nodes.Add(constant);
            reduction.Input.Add(dimension);
        }
        nodes.Add(reduction);

        // A zero norm must give zero even when a tiny nonzero input underflows.
        string zero = Scalar(0), one = Scalar(1);
        string empty = names.NewNode("iszero"), divisor = names.NewNode("divisor"), ratio = names.NewNode("ratio");
        nodes.Add(Node("Equal", empty, norm, zero));
        nodes.Add(Node("Where", divisor, empty, one, norm));
        nodes.Add(Node("Div", ratio, input, divisor));
        nodes.Add(Node("Where", output, empty, zero, ratio));
        if (promote) nodes.Add(PortableKernels.Cast(op.Domain, output, op.Output[0], (int)type));

        NodeProto Node(string kind, string target, params string[] operands) => new()
        {
            Domain = op.Domain, OpType = kind, Input = { operands }, Output = { target }
        };

        string Scalar(int value)
        {
            var tensor = type == ScalarType.Float64
                ? new TensorProto { DataType = (int)ScalarType.Float64, DoubleData = { value } }
                : new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { value } };
            string name = names.NewNode("scalar");
            var constant = Node("Constant", name);
            constant.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor, T = tensor });
            nodes.Add(constant);
            return name;
        }
    }
}
