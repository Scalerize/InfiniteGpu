using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;
using Dimension = Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>TensorScatter updates one sequence per row. Build the indices by
/// broadcasting the position vector, and let ScatterElements update the cache.</summary>
internal static class PortableTensorScatter
{
    internal static bool Expand(NodeProto node, KernelTypes types, GraphNames names, List<NodeProto> nodes)
    {
        long raw = -2;
        bool circular = false;
        foreach (var attr in node.Attribute)
        {
            switch (attr.Name, attr.Type)
            {
                case ("mode", AttributeProto.Types.AttributeType.String):
                    circular = attr.S.ToStringUtf8() switch
                    {
                        "linear" => false, "circular" => true, _ => throw OnnxFields.Malformed()
                    };
                    break;
                case ("axis", AttributeProto.Types.AttributeType.Int):
                    raw = attr.I;
                    break;
                default: throw OnnxFields.Malformed();
            }
        }

        string cache = node.Input[0], update = node.Input[1];
        string? starts = node.Input.Count > 2 && node.Input[2].Length > 0 ? node.Input[2] : null;
        if (types.Shape(cache) is not { Dim: var past } || types.Shape(update) is not { Dim: var current })
            return false;
        int rank = past.Count;
        if (rank is < 2 or > TensorLayout.MaxRank || current.Count != rank || raw <= -rank || raw >= rank || raw == 0)
            throw OnnxFields.Malformed();
        int axis = (int)(raw < 0 ? raw + rank : raw);
        for (int i = 0; i < rank; ++i)
            if (i != axis && !KernelTypes.SameExtent(past[i], current[i])) return false;
        if (starts != null && (types.Resolve(starts) != 7 || types.Shape(starts)?.Dim is not [var rows] ||
            !KernelTypes.SameExtent(past[0], rows))) return false;
        if (!Extent(past[axis], out long length) || !Extent(current[axis], out long count)) return false;
        if (count > length) throw OnnxFields.Malformed();

        string zero = Scalar(0), steps = Function("Range", zero, Scalar(count), Scalar(1));
        string positions = Align(steps, axis);
        if (starts != null)
        {
            string capacity = Scalar(length);
            // Normalize first so even Int64.MaxValue + a nonzero offset cannot overflow.
            // An invalid linear write must fail instead of wrapping a negative index.
            if (circular) starts = Function("Mod", starts, capacity);
            else
            {
                string outside = Function("Or", Function("Less", starts, zero), Function("Greater", starts, Scalar(length - count)));
                starts = Function("Where", outside, capacity, starts);
            }
            positions = Function("Add", Align(starts, 0), positions);
            if (circular) positions = Function("Mod", positions, capacity);
        }
        string indices = Function("Expand", positions, Function("Shape", update));
        nodes.Add(new NodeProto
        {
            Domain = node.Domain, OpType = "ScatterElements", Input = { cache, indices, update },
            Output = { node.Output[0] }, Attribute = { Integer("axis", axis) }
        });
        return true;

        string Function(string kind, params string[] operands)
        {
            string name = names.NewNode("cache");
            nodes.Add(new NodeProto { Domain = node.Domain, OpType = kind, Input = { operands }, Output = { name } });
            return name;
        }

        string Scalar(long value)
        {
            string name = Function("Constant");
            nodes[^1].Attribute.Add(Integer("value_int", value));
            return name;
        }

        string Align(string vector, int position)
        {
            string name = Function("Constant");
            var axes = new AttributeProto { Name = "value_ints", Type = AttributeProto.Types.AttributeType.Ints };
            for (int i = 0; i < rank; i++) if (i != position) axes.Ints.Add(i);
            nodes[^1].Attribute.Add(axes);
            return Function("Unsqueeze", vector, name);
        }
    }

    private static AttributeProto Integer(string name, long value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };

    private static bool Extent(Dimension d, out long value)
    {
        value = d.DimValue;
        return d.ValueCase == Dimension.ValueOneofCase.DimValue && value is > 0 and <= int.MaxValue;
    }

}
