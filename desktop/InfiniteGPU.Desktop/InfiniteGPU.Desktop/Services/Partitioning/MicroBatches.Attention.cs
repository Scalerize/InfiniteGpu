using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    private static Flow AttentionRows(OnnxGraph graph, NodeProto node, Flow[] flow)
    {
        var kernel = HeadKernel.Describe(graph, node) ?? throw Unsupported();
        var row = new Flow(Kind.Data, 0);
        for (int i = 0; i < node.Input.Count; i++)
        {
            if (node.Input[i].Length == 0) continue;
            var input = graph[node.Input[i]];
            var source = flow[input.Id];
            var shape = input.Layout.Dimensions;
            if (i == kernel.Mask)
            {
                // A rank-three mask indexes heads, never examples. A singleton
                // leading axis on a rank-four mask is shared by every example.
                if (source == row && shape.Length == 4 ||
                    source.Kind == Kind.Independent && (shape.Length < 4 || shape[0] == 1)) continue;
                throw Unsupported();
            }
            if (kernel.Microsoft && i == 3)
            {
                if (source.Kind != Kind.Independent || shape.Length != 1) throw Unsupported();
                continue;
            }
            if (source != row) throw Unsupported();
            // The compact 3*B+2 padding representation includes cumulative indices
            // and cannot be sliced like one length per row.
            if (kernel.Microsoft && i == 4 && (shape.Length is < 1 or > 3 || shape[0] != kernel.Layout.Batch))
                throw Unsupported();
        }
        return row;
    }
}
