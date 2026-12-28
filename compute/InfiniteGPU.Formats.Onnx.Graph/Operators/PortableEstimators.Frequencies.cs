using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class PortableEstimators
{
    // Match all terms of the same length at once. The last axis indexes the vocabulary.
    // Avoid creating a dense N × tokens × vocabulary mask for large language models.
    private bool Frequencies(long[]? shape, CancellationToken token)
    {
        if (shape is not ([> 0] or [> 0, > 0]) || node.Input.Count != 1 ||
            types.Resolve(X) != (int)ScalarType.Int64 ||
            Get("max_gram_length") is not { Type: Field.Int, HasI: true, I: >= 1 and <= 8 } longest ||
            Get("min_gram_length") is not { Type: Field.Int, HasI: true, I: >= 1 and <= 8 } shortest ||
            Get("max_skip_count") is not { Type: Field.Int, HasI: true, I: >= 0 and <= 7 } skips ||
            shortest.I > longest.I ||
            Get("mode") is not { Type: Field.String, HasS: true, S.Length: <= 5 } behavior ||
            Get("pool_strings") != null || Integers("pool_int64s", TensorLiteral.MaximumElements) is not { } pool ||
            Integers("ngram_counts", 8) is not { } offsets || offsets.Length != longest.I || offsets[0] != 0 ||
            Integers("ngram_indexes", TensorLiteral.MaximumElements) is not { } indexes) return false;

        string mode = behavior.S.ToStringUtf8();
        var weights = Get("weights");
        long rows = shape.Length == 1 ? 1 : shape[0];
        long width = shape[^1];
        if (mode is not ("TF" or "IDF" or "TFIDF") ||
            weights != null && (weights.Type != Field.Floats || weights.Floats.Count != indexes.Length ||
                !weights.Floats.All(float.IsFinite)) ||
            width > TensorLiteral.MaximumElements || rows > (1L << 21) / width / pool.Length / (skips.I + 1) ||
            width <= (longest.I - 1) * (skips.I + 1) ||
            mode == "TFIDF" && weights != null && width * (skips.I + 1) > 256) return false;

        var order = new long[indexes.Length];
        Array.Fill(order, -1L);
        for (int i = 0; i < indexes.Length; ++i)
        {
            if (indexes[i] < 0 || indexes[i] >= order.Length || order[indexes[i]] != -1) return false;
            order[indexes[i]] = i;
        }
        var groups = new List<(int Size, int Terms, int Start)>();
        int total = 0;
        for (int i = 0; i < offsets.Length; ++i)
        {
            int size = i + 1;
            long end = size == offsets.Length ? pool.Length : offsets[size];
            if (end < offsets[i] || end > pool.Length || (end - offsets[i]) % size != 0) return false;
            int terms = (int)(end - offsets[i]) / size;
            if (terms == 0) continue;
            if (size < shortest.I) return false;
            var unique = new HashSet<ArraySegment<long>>(TermEquality.Instance);
            for (int position = (int)offsets[i]; position < end; position += size)
                if (!unique.Add(new ArraySegment<long>(pool, position, size))) return false;
            total += terms;
            groups.Add((size, terms, (int)offsets[i]));
        }
        if (total != order.Length) return false;

        string input = X;
        if (shape.Length == 1)
        {
            input = names.Fresh("document");
            Axis(input, "Unsqueeze", X, 0, 13);
        }
        var counts = new List<string>(groups.Count);
        foreach (var group in groups)
        {
            string? count = null;
            var columns = new string[group.Size];
            for (int j = 0; j < columns.Length; ++j)
            {
                var column = new long[group.Terms];
                for (int i = 0; i < column.Length; ++i) column[i] = pool[group.Start + i * group.Size + j];
                columns[j] = graph.Vector(column);
            }

            // Unigrams are visited once. Longer n-grams use every admissible stride.
            int maximum = group.Size == 1 ? 1 : (int)skips.I + 1;
            for (int stride = 1; stride <= maximum; ++stride)
            {
                token.ThrowIfCancellationRequested();
                int windows = (int)width - (group.Size - 1) * stride;
                string? match = null;
                for (int j = 0; j < group.Size; ++j)
                {
                    string values = input;
                    if (group.Size > 1)
                    {
                        var indices = new long[windows];
                        for (int i = 0; i < windows; i++) indices[i] = i + j * stride;
                        values = graph.Call("Gather", [input, graph.Vector(indices)], Integer("axis", 1));
                    }
                    var expanded = names.Fresh("tokens");
                    Axis(expanded, "Unsqueeze", values, 2, 13);
                    string matches = graph.Call("Equal", [expanded, columns[j]]);
                    match = match == null ? matches : graph.Call("And", [match, matches]);
                }
                string sum = names.Fresh("frequency");
                Axis(sum, "ReduceSum", graph.Cast(match!, 1), 1, 13);
                count = count == null ? sum : graph.Call("Add", [count, sum]);
            }
            counts.Add(count!);
        }
        string combined = counts.Count == 1 ? counts[0] : graph.Call("Concat", counts.ToArray(), Integer("axis", 2));
        if (order.Where((v, i) => v != i).Any())
            combined = graph.Call("Gather", [combined, graph.Vector(order)], Integer("axis", 2));
        if (mode == "IDF") combined = graph.Cast(graph.Call("Greater", [combined, Scalar(0)]), 1);
        if (mode != "TF" && weights != null) combined = graph.Call("Mul", [combined, Weights(weights, total)]);
        var rowsOutput = shape.Length == 1 ? names.Fresh("row") : Y;
        Axis(rowsOutput, "Squeeze", combined, 1, 13);
        if (shape.Length == 1) Axis(Y, "Squeeze", rowsOutput, 0, 13);
        return true;
    }

    private sealed class TermEquality : IEqualityComparer<ArraySegment<long>>
    {
        internal static readonly TermEquality Instance = new();
        public bool Equals(ArraySegment<long> a, ArraySegment<long> b) => a.AsSpan().SequenceEqual(b.AsSpan());
        public int GetHashCode(ArraySegment<long> values)
        {
            var code = new HashCode();
            foreach (long value in values.AsSpan()) code.Add(value);
            return code.ToHashCode();
        }
    }
}
