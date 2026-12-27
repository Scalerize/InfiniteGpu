using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Additional semantics required by both the sample and column proofs.
/// The versioned shape kernel validates the block dimensions before either pass.</summary>
internal static class FourBitProjection
{
    internal static bool Supports(OperatorKey key, NodeProto node)
    {
        if (key is not { Domain: "com.microsoft", Name: "MatMulNBits", Version: 1 } ||
            node.Input.Count is < 3 or > 6 || node.Input.Count > 4 && node.Input[4].Length != 0 ||
            node.Output.Count != 1) return false;
        // K, N and block_size have already been checked by the shape rule.
        if (node.Attribute.Count is < 3 or > 5) return false;
        var seen = new HashSet<string>();
        foreach (var attr in node.Attribute)
        {
            if (attr.Type != AttributeProto.Types.AttributeType.Int ||
                attr.RefAttrName.Length > 0 || !seen.Add(attr.Name)) return false;
            switch (attr.Name)
            {
                case "K" or "N" or "block_size":
                case "bits" when attr.I == 4:
                case "accuracy_level" when attr.I is 0 or 1:
                    break;
                default:
                    return false;
            }
        }
        return seen.Contains("K") && seen.Contains("N") && seen.Contains("block_size");
    }
}
