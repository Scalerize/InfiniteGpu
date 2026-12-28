using System;
using System.Collections.Generic;
using System.Linq;
using global::Onnx;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class PortableEstimators
{
    // ai.onnx.ml 5 addresses two distinct tables, one for branches and one for leaves.
    // The branch index is never interpreted as a leaf index without its discriminator.
    private DecisionForest? ReadForest()
    {
        if (Get("n_targets") is not { Type: Field.Int, HasI: true, I: 1 } ||
            Get("post_transform") is not (null or { Type: Field.Int, HasI: true, I: 0 }) ||
            Get("aggregate_function") is not (null or { Type: Field.Int, HasI: true, I: 0 or 1 }) ||
            Get("membership_values") != null || Integers("tree_roots") is not { } trees ||
            Integers("nodes_featureids") is not { } columns ||
            Integers("leaf_targetids") is not { } targets || targets.Any(static n => n != 0)) return null;

        int count = columns.Length;
        if (count + targets.Length > NodeLimit ||
            Get("nodes_modes") is not { Type: Field.Tensor, T: { DataType: 2, Dims: [var size],
                ExternalData.Count: 0, Segment: null, DataLocation: TensorProto.Types.DataLocation.Default } modes } ||
            size != count ||
            Numbers("nodes_splits", count, typed: true) is not { } splits ||
            Numbers("leaf_weights", targets.Length, typed: true) is not { } weights ||
            Get("nodes_hitrates") != null && Numbers("nodes_hitrates", count, typed: true) == null ||
            Directions(count) is not { } directions ||
            Children("true") is not { } yes || Children("false") is not { } no ||
            trees.Any(n => n < 0 || n >= count)) return null;
        _ = DenseTensorData.Inline(modes);

        var nodes = new Decision[count + targets.Length];
        for (int i = 0; i < count; ++i)
        {
            int mode = modes.RawData.IsEmpty ? modes.Int32Data[i] : modes.RawData.Span[i];
            string? op = mode switch
            {
                0 => "LessOrEqual", 1 => "Less", 2 => "GreaterOrEqual", 3 => "Greater", 4 => "Equal", _ => null
            };
            if (op == null || columns[i] is < 0 or > int.MaxValue) return null;
            nodes[i] = new((int)columns[i], op, splits[i], yes[i], no[i], directions[i] != 0);
        }
        for (int index = 0; index < weights.Length; ++index)
            nodes[count + index] = new(0, null, 0, 0, 0, false, [weights[index]]);
        return new(nodes, Array.ConvertAll(trees, static n => (int)n), Get("aggregate_function")?.I == 0);

        int[]? Children(string side)
        {
            if (Integers("nodes_" + side + "nodeids") is not { } positions ||
                Integers("nodes_" + side + "leafs") is not { } leaf ||
                positions.Length != count || leaf.Length != count) return null;
            var ids = new int[count];
            for (int i = 0; i < count; i++)
            {
                if (leaf[i] is not (0 or 1) || positions[i] < 0 ||
                    positions[i] >= (leaf[i] == 0 ? count : targets.Length)) return null;
                ids[i] = (int)positions[i] + (leaf[i] == 0 ? 0 : count);
            }
            return ids;
        }
    }

    // Versions 1 and 3 number nodes within each tree. Their score records use separate
    // (tree, node, target) keys, including one record per class on multi-class leaves.
    private DecisionForest? ReadLegacyForest()
    {
        bool classifier = node.OpType == "TreeEnsembleClassifier";
        var labels = classifier ? Labels("classlabels_int64s") : null;
        if (!RawScores() ||
            classifier && (labels == null || labels.Ints.Count > ScoreLimit) ||
            !classifier && Get("n_targets") is not { Type: Field.Int, HasI: true, I: >= 1 and <= ScoreLimit } ||
            Get("aggregate_function") is not (null or { Type: Field.String, HasS: true, S.Length: <= 7 }) ||
            Integers("nodes_treeids") is not { } trees) return null;
        int outputs = labels?.Ints.Count ?? (int)Get("n_targets")!.I;
        string aggregate = Get("aggregate_function")?.S.ToStringUtf8() ?? "SUM";
        int count = trees.Length;
        if (aggregate is not ("SUM" or "AVERAGE") ||
            Get("nodes_modes") is not { Type: Field.Strings } modes || modes.Strings.Count != count ||
            Integers("nodes_featureids") is not { } columns || columns.Length != count ||
            Integers("nodes_nodeids") is not { } ids || ids.Length != count ||
            Integers("nodes_truenodeids") is not { } yes || yes.Length != count ||
            Integers("nodes_falsenodeids") is not { } no || no.Length != count ||
            Directions(count) is not { } directions || Numbers("nodes_values", count) is not { } splits ||
            (Get("nodes_hitrates") != null || Get("nodes_hitrates_as_tensor") != null) &&
                Numbers("nodes_hitrates", count) == null) return null;
        float[]? bias = null;
        if ((Get("base_values") != null || Get("base_values_as_tensor") != null) &&
            (bias = Numbers("base_values", outputs)) == null) return null;

        var roots = new List<int>();
        var nodes = new Decision[count];
        for (int i = 0; i < count; ++i)
        {
            if (trees[i] == roots.Count && ids[i] == 0) roots.Add(i);
            if (roots.Count == 0 || trees[i] != roots.Count - 1 || ids[i] != i - roots[^1]) return null;
            if (modes.Strings[i].Length > 12) return null;
            var mode = modes.Strings[i].ToStringUtf8();
            if (mode == "LEAF")
            {
                nodes[i] = new(0, null, 0, 0, 0, false, new float[outputs]);
                continue;
            }

            string? op = mode switch
            {
                "BRANCH_LEQ" => "LessOrEqual", "BRANCH_LT" => "Less", "BRANCH_GTE" => "GreaterOrEqual",
                "BRANCH_GT" => "Greater", "BRANCH_EQ" => "Equal", _ => null
            };
            if (op == null || columns[i] is < 0 or > int.MaxValue ||
                !Local(roots[^1], yes[i], out int a) || !Local(roots[^1], no[i], out int b)) return null;
            nodes[i] = new((int)columns[i], op, splits[i], a, b, directions[i] != 0);
        }

        string prefix = classifier ? "class_" : "target_";
        int limit = outputs * count;
        if (Integers(prefix + "ids", limit) is not { } targets ||
            Integers(prefix + "treeids", limit) is not { } owner || owner.Length != targets.Length ||
            Integers(prefix + "nodeids", limit) is not { } leaves || leaves.Length != targets.Length ||
            Numbers(prefix + "weights", targets.Length) is not { } weights) return null;
        var seen = new bool[limit];
        for (int j = 0; j < targets.Length; j++)
        {
            if (owner[j] < 0 || owner[j] >= roots.Count || targets[j] < 0 || targets[j] >= outputs ||
                !Local(roots[(int)owner[j]], leaves[j], out int index) ||
                nodes[index].Scores is not { } scores || seen[index * outputs + (int)targets[j]]) return null;
            scores[(int)targets[j]] = weights[j];
            seen[index * outputs + (int)targets[j]] = true;
        }
        // Keep sparse multiclass score tables native. An absent score is distinct from
        // a real zero in the classifier's winner selection and in some aggregators.
        if (nodes.Count(static n => n.Scores != null) * outputs != targets.Length) return null;
        return new(nodes, roots.ToArray(), aggregate == "AVERAGE", bias, labels);

        bool Local(int root, long position, out int index)
        {
            index = -1;
            if (position < 0 || position >= count - root) return false;
            index = root + (int)position;
            return trees[index] == trees[root];
        }
    }
}
