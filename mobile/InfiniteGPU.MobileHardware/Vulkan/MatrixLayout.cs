using InfiniteGPU.Compute.Operators;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Mobile.Diagnostics.Vulkan;

/// <summary>Static binding of external tensors to one closed Vulkan FP32 dispatch.</summary>
internal readonly record struct MatrixLayout(int Rows, int Inner, int Columns, int Left, int Right, int Bias,
    MatrixBias Broadcast, bool Relu)
{
    internal int InputCount => (Left == Right ? 1 : 2) + (Bias < 0 ? 0 : 1);
    internal int LeftBytes => checked(Rows * Inner * sizeof(float));
    internal int RightBytes => checked(Inner * Columns * sizeof(float));
    internal int BiasBytes => checked(ConvSpirv.BiasElements(Broadcast, Rows, Columns) * sizeof(float));
    internal int OutputBytes => checked(Rows * Columns * sizeof(float));

    internal static MatrixLayout Read(TensorRegion graph) => Match(graph) ?? throw new NotSupportedException();

    internal static MatrixLayout? Match(TensorRegion graph)
    {
        int first = graph.InputCount;
        if (first is < 1 or > 3 || graph.Steps.Length is < 1 or > 3 ||
            graph.Values.Any(t => t.Type != ScalarType.Float32) ||
            graph.Steps[0] is not { Operation: TensorOperation { Kind: OperationKind.MatMul }, Inputs: [var a, var b] } ||
            graph.Values[a].Dimensions is not [var rows, var inner] ||
            graph.Values[b].Dimensions is not [var depth, var columns] || depth != inner ||
            rows is < 1 or > 512 || inner is < 1 or > 512 || columns is < 1 or > 512 ||
            graph.Outputs is not [var result] || result != graph.Values.Length - 1)
            return null;

        int next = 1, bias = -1;
        var broadcast = MatrixBias.None;
        if (graph.Steps.Length > next &&
            graph.Steps[next] is { Operation: TensorOperation { Kind: OperationKind.Add }, Inputs: [var l, var r] })
        {
            bias = l == first ? r : r == first ? l : -1;
            if (bias < 0 || bias >= first || bias == a || bias == b) return null;
            broadcast = graph.Values[bias].Dimensions switch
            {
                [] or [1] or [1, 1] => MatrixBias.Scalar,
                [var n] when n == columns => MatrixBias.PerColumn,
                [1, var n] when n == columns => MatrixBias.PerColumn,
                [var m, 1] when m == rows => MatrixBias.PerRow,
                [var m, var n] when m == rows && n == columns => MatrixBias.PerElement,
                _ => MatrixBias.None
            };
            if (broadcast == MatrixBias.None) return null;
            ++next;
        }

        bool relu = graph.Steps.Length > next &&
            graph.Steps[next] is { Operation: TensorOperation { Kind: OperationKind.Relu }, Inputs: [var argument] } &&
            argument == first + next - 1;
        if (next + (relu ? 1 : 0) != graph.Steps.Length) return null;

        var layout = new MatrixLayout((int)rows, (int)inner, (int)columns, a, b, bias, broadcast, relu);
        if (first != layout.InputCount || graph.Values[result].Bytes != layout.OutputBytes ||
            bias >= 0 && graph.Values[bias].Bytes != layout.BiasBytes) return null;
        return layout;
    }

    internal uint[] Code() => ConvSpirv.Matrix(Rows, Inner, Columns, Broadcast, Relu);
}
