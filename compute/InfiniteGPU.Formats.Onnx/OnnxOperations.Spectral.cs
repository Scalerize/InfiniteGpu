using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static SpectralTransform? ReadSpectrum(NodeProto node, OperationKind kind, long opset,
        int rank, IReadOnlyList<TensorProto?>? parameters)
    {
        bool frames = kind == OperationKind.STFT;
        if (rank is < 2 or > 32 || node.Input.Count < (frames ? 2 : 1) ||
            node.Input.Count > (frames ? 4 : opset < 20 ? 2 : 3) || node.Input[0].Length == 0 ||
            node.Output is not [{ Length: > 0 }] || node.Input.Contains(node.Output[0])) return null;
        if (parameters != null)
        {
            if (parameters.Count != node.Input.Count) return null;
            for (int i = 0; i < parameters.Count; ++i)
                if (parameters[i] is { } p && (p.Name.Length == 0 || p.Name != node.Input[i])) return null;
        }

        bool Has(int slot) => node.Input.Count > slot && node.Input[slot].Length != 0;
        long? Number(int slot) => parameters?[slot] is { } p && IndexVector(p, 1, scalar: true) is [long value]
            ? value : null;

        long one = Integer(node, "onesided", frames ? 1 : 0);
        if (one is not (0 or 1)) return null;
        if (frames)
        {
            if (rank > 3 || !Has(1) || !Accepts(node, "onesided") ||
                Number(1) is not long step || step is < 1 or > int.MaxValue) return null;
            int? width = null;
            if (Has(3))
            {
                if (Number(3) is not long n || n is < 1 or > int.MaxValue ||
                    parameters![3]!.DataType != parameters[1]!.DataType) return null;
                width = (int)n;
            }
            return SpectralTransform.Framed((int)step, width, Has(2), one != 0);
        }

        long inverse = Integer(node, "inverse", 0);
        if (inverse is not (0 or 1) || !(opset < 20
            ? Accepts(node, "inverse", "onesided", "axis") : Accepts(node, "inverse", "onesided"))) return null;
        long axis = opset < 20 ? Integer(node, "axis", 1) : -2;
        if (Has(2))
        {
            if (Number(2) is not long supplied || parameters![2]!.DataType != (int)ScalarType.Int64) return null;
            axis = supplied;
        }
        if (axis < -rank || axis >= rank - 1 || axis == -1) return null;
        int? length = null;
        if (Has(1))
        {
            if (Number(1) is not long n || n is < 1 or > int.MaxValue) return null;
            length = (int)n;
        }
        return SpectralTransform.Discrete((int)(axis < 0 ? axis + rank : axis), length, inverse != 0, one != 0);
    }
}
