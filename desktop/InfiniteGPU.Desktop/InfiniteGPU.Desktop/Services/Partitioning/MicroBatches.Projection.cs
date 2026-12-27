using System;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    // Use the physical K, M and N axes from the partitioner, including transposed
    // Gemm products and ONNX's implicit promotion and removal of vector axes.
    private static Flow Projection(OnnxGraph graph, Flow[] flow, NodeProto node, TensorEdge output, int weightSlot = 1)
    {
        // QLinearMatMul interleaves quantization parameters with the operands.
        TensorEdge Edge(int slot) => graph[node.Input[slot == 1 ? weightSlot : slot]];
        Flow Input(int slot) => flow[Edge(slot).Id];
        int Rank(int slot) => Edge(slot).Layout.Dimensions.Length;
        bool Has(int slot) => node.Input.Count > slot && node.Input[slot].Length != 0;
        bool gemm = node.OpType == "Gemm";
        bool Transposed(string name) => gemm && node.Attribute.FirstOrDefault(a => a.Name == name)?.I == 1;
        var schema = graph.Schema(node);
        bool Resolve(ProjectionAxis axis, out ProjectionPartition part) =>
            ProjectionPartition.TryResolve(schema, Rank(0), Rank(1), Transposed("transA"), Transposed("transB"), axis, out part);
        int rank = output.Layout.Dimensions.Length;
        if (!Resolve(ProjectionAxis.Contracted, out var product) || product.OutputRank != rank ||
            Edge(0).Layout.Dimensions[product.InputAxis] != Edge(1).Layout.Dimensions[product.WeightAxis])
            throw Unsupported();

        int prefix = Math.Max(0, Math.Max(Rank(0), Rank(1)) - 2);
        int result = -1;
        for (int i = 0; i < 2; i++)
        {
            var item = Input(i);
            if (item.Kind == Kind.Independent) continue;
            if (item.Kind != Kind.Data || item.Position == (i == 0 ? product.InputAxis : product.WeightAxis))
                throw Unsupported();
            int axis;
            if (item.Position < Rank(i) - 2) axis = prefix - (Rank(i) - 2) + item.Position;
            else if (Resolve(i == 0 ? ProjectionAxis.Rows : ProjectionAxis.Columns, out var free)) axis = free.OutputAxis;
            else throw Unsupported();
            if (result != -1 && result != axis) throw Unsupported();
            result = axis;
        }
        if (result < 0) throw Unsupported();

        for (int i = 0; i < 2; i++)
        {
            int local = result - prefix + Rank(i) - 2;
            if (result < prefix && local >= 0 && Input(i).Kind == Kind.Independent &&
                Edge(i).Layout.Dimensions[local] != 1) throw Unsupported();

            // Non-scalar integer zero points may depend on the same row or
            // column as their operand. Only a singleton can be reused there.
            if (node.OpType != "MatMulInteger" || !Has(i + 2)) continue;
            var dims = Edge(i + 2).Layout.Dimensions;
            if (Input(i + 2).Kind != Kind.Independent) throw Unsupported();
            if (Input(i).Kind == Kind.Independent || dims.Length == 0) continue;
            int slot = dims.Length == 1 && result >= prefix ? 0 : Input(i).Position - Rank(i) + dims.Length;
            if (slot >= 0 && dims[slot] != 1) throw Unsupported();
        }

        // A residual [batch,N] or [batch,1] follows its own row. An
        // independent [N] or [1,N] bias must broadcast on the sample axis.
        if (gemm && Has(2))
        {
            int local = result - rank + Rank(2);
            if (Rank(2) > rank || (Input(2).Kind == Kind.Independent
                    ? local >= 0 && Edge(2).Layout.Dimensions[local] != 1
                    : local < 0 || Input(2) != new Flow(Kind.Data, local)))
                throw Unsupported();
            for (int i = 0; i < Rank(2); i++)
            {
                long width = Edge(2).Layout.Dimensions[i];
                if (width != 1 && width != output.Layout.Dimensions[rank - Rank(2) + i]) throw Unsupported();
            }
        }
        return new(Kind.Data, result);
    }
}
