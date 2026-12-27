using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private readonly bool _canAssembleFourBitColumns =
        graph.Model.OpsetImport.Any(v => v.Domain == "com.microsoft" && v.Version == 1) &&
        // The only new operation is a Concat over float output columns. Its
        // schema has stayed at 13 across the 25/26 runtime boundary.
        graph.Model.OpsetImport.Any(v => v.Domain.Length == 0 &&
            v.Version <= LibrarySchemas.Standard.LatestStandardOpset &&
            LibrarySchemas.Standard.Onnx(new("", "Concat", v.Version)) is { Since: 13, Deprecated: false });

    // MatMulNBits packs each output channel independently as [N, groups, bytes].
    // Slicing N leaves the low/high nibble order, K and partial final block intact.
    private Projection? FourBitColumns(NodeProto node)
    {
        if (!_canAssembleFourBitColumns) return null;
        var key = graph.Key(node);
        if (!FourBitProjection.Supports(key, node) ||
            graph.Schemas.Resolve(key) is not { Rule: PartitionRule.Projection, Effects: OperatorEffects.None } schema ||
            schema.Key != key || graph.Shapes.Bind(key) != OperatorShapes.Standard.Bind(key)) return null;

        var output = graph[node.Output[0]].Layout;
        if (output is not { ElementType: 1, Dimensions: [.., > 1] } || output.ByteCount == 0) return null;
        int columns = checked((int)output.Dimensions[^1]);
        var parts = new List<Operand>(node.Input.Count - 1);
        for (int i = 1; i < node.Input.Count; ++i)
        {
            if (node.Input[i].Length == 0) continue;
            var input = graph[node.Input[i]];
            if (input.Dense is not { Dims.Count: > 0 } weight || input.Bytes == 0 || !input.Layout.CanTransfer)
                return null;
            // [N * groups] and [N * ceil(groups / 2)] are valid flattened tables
            // for scales and packed zero points. The rank boundary follows N.
            long first = weight.Dims[0];
            if (first < columns || first % columns != 0 || weight.Dims.Count > 1 && first != columns)
                return null;
            parts.Add(new(i, 0, weight, [], checked((int)(first / columns))));
        }
        return new(node, columns, output.Dimensions.Length - 1, parts.ToArray());
    }
}
