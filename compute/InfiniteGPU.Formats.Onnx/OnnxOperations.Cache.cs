using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    internal static CacheUpdate? ReadCache(NodeProto node, int rank)
    {
        if (rank is < 2 or > 32 || node.Input.Count is not (2 or 3) ||
            node.Input[0].Length == 0 || node.Input[1].Length == 0 ||
            node.Output is not [{ Length: > 0 }] || node.Input.Contains(node.Output[0]) ||
            !Accepts(node, "axis", "mode")) return null;
        long raw = Integer(node, "axis", -2);
        if (raw <= -rank || raw >= rank || raw == 0) return null;
        var mode = node.Attribute.FirstOrDefault(a => a.Name == "mode")?.S.ToStringUtf8();
        return mode is null or "linear" or "circular"
            ? new CacheUpdate((int)(raw < 0 ? raw + rank : raw),
                node.Input.Count == 3 && node.Input[2].Length != 0, mode == "circular")
            : null;
    }
}
