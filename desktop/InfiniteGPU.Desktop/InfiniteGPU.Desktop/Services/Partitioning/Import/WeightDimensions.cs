using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Shape and Size depend only on a frozen tensor's verified directory. A stage
/// using that metadata must not pull the entire weight from another stage or the Hub.</summary>
internal static class WeightDimensions
{
    internal static void Fold(ModelProto model, CancellationToken ct)
    {
        var graph = model.Graph;
        if (!graph.Node.Any(n => n.OpType is "Shape" or "Size")) return;
        var opset = model.OpsetImport.FirstOrDefault(o => o.Domain is "" or "ai.onnx")?.Version ?? 0;
        if (opset < 9) return;
        var data = new Dictionary<string, TensorLayout>(StringComparer.Ordinal);
        foreach (var weight in graph.Initializer)
        {
            if (weight.DataLocation != TensorProto.Types.DataLocation.External || weight.Dims.Count > TensorLayout.MaxRank)
                continue;
            if (!data.TryAdd(weight.Name, new(weight.DataType, weight.Dims.ToArray()))) throw Invalid();
        }
        foreach (var input in graph.Input) data.Remove(input.Name);
        foreach (var node in graph.Node)
        {
            ct.ThrowIfCancellationRequested();
            if (node.Domain is not ("" or "ai.onnx") || node.Input.Count != 1 || node.Output.Count != 1 ||
                node.OpType is not ("Shape" or "Size" or "Transpose" or "Identity" or "Cast") ||
                !data.TryGetValue(node.Input[0], out var weight)) continue;
            var schema = LibrarySchemas.Standard.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, opset));
            if (schema == null) continue;
            schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
            if (node.OpType is "Shape" or "Size" && node.Attribute.Any(a =>
                node.OpType == "Size" || opset < 15 || a.Name is not ("start" or "end") ||
                a.Type != AttributeProto.Types.AttributeType.Int)) throw Invalid();
            var value = ShapeInference.Output(node, [weight], 0, null);
            if (node.OpType is not ("Shape" or "Size"))
            {
                if (!data.TryAdd(node.Output[0], value)) throw Invalid();
                continue;
            }

            var tensor = new TensorProto { DataType = 7 };
            tensor.Dims.Add(value.Dimensions);
            tensor.Int64Data.Add(value.Integers ?? throw Invalid());
            node.OpType = "Constant";
            node.Input.Clear();
            node.Attribute.Clear();
            node.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor, T = tensor });
        }
    }

    private static InvalidDataException Invalid() => new("Invalid shape expression over external weights.");
}
