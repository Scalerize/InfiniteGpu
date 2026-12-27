using System;
using System.Collections.Generic;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    /// <summary>Infer a contraction's axes without expanding the operand broadcast or materializing a tensor.</summary>
    private static TensorLayout Einsum(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var encoded = Attribute(call.Node, "equation")?.S;
        if (encoded is not { Length: <= 65536 } || call.Inputs.Length == 0) throw Invalid();
        string equation = encoded.ToStringUtf8().Replace(" ", string.Empty, StringComparison.Ordinal);
        int arrow = equation.IndexOf("->", StringComparison.Ordinal);
        string[] terms = (arrow < 0 ? equation : equation[..arrow]).Split(',');
        if (terms.Length != call.Inputs.Length) throw Invalid();

        int type = call.Input(0).ElementType;
        var sizes = new long[128];
        var counts = new int[128];
        var operand = new int[128];
        var diagonal = new long[128];
        long[]? ellipsis = null;
        for (int i = 0; i < terms.Length; i++)
        {
            var input = call.Input(i);
            if (input.ElementType != type) throw Invalid();
            var dims = input.Dimensions;
            string term = terms[i];
            int dots = term.IndexOf("...", StringComparison.Ordinal);
            int spread = dims.Length - term.Length + (dots < 0 ? 0 : 3);
            if (spread < 0 || dots < 0 && spread != 0) throw Invalid();
            int axis = 0;
            for (int j = 0; j < term.Length; j++)
            {
                if (j == dots)
                {
                    if (axis > dims.Length - spread || ellipsis != null && ellipsis.Length != spread)
                        throw Invalid();
                    var group = dims.AsSpan(axis, spread);
                    ellipsis = ellipsis == null ? group.ToArray() : Broadcast(ellipsis, group);
                    axis += spread;
                    j += 2;
                    continue;
                }
                char label = term[j];
                if (!char.IsAsciiLetter(label) || axis >= dims.Length) throw Invalid();
                long value = dims[axis++];
                if (operand[label] == i + 1 && value != diagonal[label]) throw Invalid();
                operand[label] = i + 1;
                diagonal[label] = value;
                if (counts[label]++ == 0 || sizes[label] == 1) sizes[label] = value;
                else if (value != 1 && value != sizes[label]) throw Invalid();
            }
            if (axis != dims.Length) throw Invalid();
        }

        var result = new List<long>();
        if (arrow < 0)
        {
            if (ellipsis != null) result.AddRange(ellipsis);
            for (int i = 0; i < counts.Length; i++)
                if (counts[i] == 1) result.Add(sizes[i]);
        }
        else
        {
            for (int i = arrow + 2; i < equation.Length; i++)
            {
                char label = equation[i];
                if (label == '.' && ellipsis != null && equation.AsSpan(i).StartsWith("...", StringComparison.Ordinal))
                {
                    result.AddRange(ellipsis);
                    ellipsis = null;
                    i += 2;
                }
                else
                {
                    if (!char.IsAsciiLetter(label) || counts[label] == 0) throw Invalid();
                    counts[label] = 0;
                    result.Add(sizes[label]);
                }
            }
        }
        if (result.Count > TensorLayout.MaxRank) throw Invalid();
        return new(type, [.. result]);
    }
}
