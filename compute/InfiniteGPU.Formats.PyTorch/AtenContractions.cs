using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static ColumnNorm ColumnReduction(AtenArguments args)
    {
        double order = args.Number("ord", 0);
        if (order is not (1 or -1)) throw Unsupported();
        long[] axes = args.Get("dim") == null ? [-2, -1] : args.Axes("dim");
        if (axes.Length != 2) throw Invalid();
        return new(axes[0], axes[1], order == -1, args.Flag("keepdim"));
    }

    private static DenseContraction DenseCall(string name, OperationKind kind,
        IReadOnlyList<TensorSpec> inputs, AtenArguments arguments)
    {
        if (name == "chain_matmul" && inputs.Any(x => x.Dimensions.Length != 2)) throw Unsupported();
        long? axis = arguments.Get("dim") is AtenInteger position ? position.Value :
            name == "linalg_cross" ? -1 : null;
        return new(kind, axis);
    }

    private static EinsteinSum TensorDot(IReadOnlyList<TensorSpec> inputs, AtenArguments arguments)
    {
        const string labels = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var lhs = inputs[0].Dimensions;
        var rhs = inputs[1].Dimensions;
        var left = arguments.Axes("dims_self");
        var right = arguments.Axes("dims_other");
        if (left.Length != right.Length || left.Length > lhs.Length || right.Length > rhs.Length)
            throw Invalid();
        if (lhs.Length + rhs.Length - left.Length > labels.Length) throw Unsupported();
        var a = labels[..lhs.Length];
        var b = new char[rhs.Length];
        var used = new bool[lhs.Length];
        for (int i = 0; i < left.Length; ++i)
        {
            int u = Normalize(left[i], lhs.Length);
            int v = Normalize(right[i], rhs.Length);
            if (used[u] || b[v] != '\0') throw Invalid();
            // torch.tensordot sums singleton contractions before the product.
            // Avoid changing rounding or non-finite behavior on those calls.
            if (lhs[u] != rhs[v]) throw Unsupported();
            used[u] = true;
            b[v] = a[u];
        }
        int next = lhs.Length;
        var result = new System.Text.StringBuilder();
        for (int i = 0; i < a.Length; ++i)
            if (!used[i]) result.Append(a[i]);
        for (int i = 0; i < b.Length; ++i)
            if (b[i] == '\0') result.Append(b[i] = labels[next++]);
        return new($"{a},{new string(b)}->{result}");

        static int Normalize(long dim, int rank)
        {
            if (dim < 0) dim += rank;
            return dim >= 0 && dim < rank ? (int)dim : throw Invalid();
        }
    }
}
