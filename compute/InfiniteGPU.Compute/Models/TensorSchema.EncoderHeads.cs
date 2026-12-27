using System.Text.Json;
using static InfiniteGPU.Compute.Models.TensorProgram;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private bool PairScore => _config.TryGetProperty("pair_score", out var pair) && pair.ValueKind == JsonValueKind.True;

    private TensorProgram? EncoderHeads(string implementation, string root, long width, bool spatial)
    {
        if (Has(root + "pooler.dense.weight")) EncoderLinear(root + "pooler.dense", width, width);
        var head = EncoderClassifier.Resolve(Has);
        long classes = 0;
        bool perToken = false;
        if (head != null)
        {
            long filtered = head.Hidden == null ? width : EncoderLinear(head.Hidden, width);
            classes = EncoderLinear(head.Output, filtered);
            bool direct = Has("classifier.weight");
            if (direct && head.Projected) EncoderLinear("classifier", width, classes);
            perToken = direct && (head.Projected || filtered == width);
        }
        if (PairScore)
        {
            if (classes != 1) throw new NotSupportedException(Incomplete);
            // V1 required a one-row direct projection over the encoder width.
            return Model(implementation, "sentence-similarity") with
            {
                ComponentTasks = perToken ? [] : [new("sentence-similarity")]
            };
        }

        var tasks = new List<string>();
        var legacy = new List<string>();
        if (Has("qa_outputs.weight") && EncoderLinear("qa_outputs", width) == 2)
            tasks.Add(spatial ? "document-question-answering" : "question-answering");
        if (spatial) return tasks.Count > 0 ? Model(implementation, tasks.ToArray()) : null;

        bool ambiguous = false;
        var components = new List<ComponentTask>();
        int maskRows = 0;
        if (head != null)
        {
            if (_config.TryGetProperty("num_labels", out var labelsCount) && labelsCount.ValueKind != JsonValueKind.Null &&
                (labelsCount.ValueKind != JsonValueKind.Number || !labelsCount.TryGetInt32(out int size) || size != classes))
                throw new NotSupportedException(Incomplete);
            var labels = ClassificationLabels.Read(_config, (int)classes);
            bool inferred = labels.Inference != null && !NonEntailment();
            var (tokens, sequence) = ClassDeclarations();
            if (tokens && !sequence && !perToken) throw new NotSupportedException(Incomplete);
            bool tokensOnly = tokens && !sequence;
            bool sequenceOnly = !tokens && (sequence || head.Hidden != null || inferred || classes == 1 || NonEntailment());
            ambiguous = perToken && !tokensOnly && !sequenceOnly;
            if (tokensOnly) tasks.Add(TokenLabel);
            else if (!ambiguous) tasks.Add(SequenceLabel);
            if (!tokensOnly && inferred)
            {
                tasks.Add(Hypothesis);
                if (labels.NeedsInverse) components.Add(new(Hypothesis, CanReplayV1: true));
            }
            legacy.Add(SequenceLabel);
            if (perToken) legacy.Add(TokenLabel);
            legacy.Add(Hypothesis);
        }
        if (MaskedTokenHead.Resolve(Has) is { } mask)
        {
            maskRows = MaskHead(mask, root, width);
            tasks.Add("fill-mask");
            if (mask.DecoderBias) components.Add(new("fill-mask", CanReplayV1: true));
        }
        tasks.Add("feature-extraction");
        tasks.Add("sentence-similarity");
        // A single linear projection can apply equally to the first token
        // or to every token. Without a declaration, neither is a default.
        if (ambiguous)
        {
            tasks.Add(SequenceLabel);
            tasks.Add(TokenLabel);
        }
        return Model(implementation, tasks.ToArray()) with
        {
            AmbiguousClassifier = ambiguous, ComponentTasks = components.ToArray(), MaskRows = maskRows,
            ReplayOnly = legacy.Except(tasks, StringComparer.Ordinal).ToArray()
        };
    }

    private (bool Tokens, bool Sequence) ClassDeclarations()
    {
        if (!_config.TryGetProperty("architectures", out var names) || names.ValueKind != JsonValueKind.Array)
            return default;
        bool tokens = false, sequence = false;
        foreach (var item in names.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string name = item.GetString()!;
            tokens |= name.EndsWith("ForTokenClassification", StringComparison.Ordinal);
            sequence |= name.EndsWith("ForSequenceClassification", StringComparison.Ordinal);
        }
        return (tokens, sequence);
    }

    private bool NonEntailment() => _config.TryGetProperty("problem_type", out var problem) &&
        problem.ValueKind == JsonValueKind.String && problem.GetString() is "regression" or "multi_label_classification";

    private int MaskHead(MaskedTokenHead head, string root, long width)
    {
        long hidden = EncoderLinear(head.Transform, width);
        EncoderNorm(head.Norm, hidden);
        if (head.Tied && _config.TryGetProperty("tie_word_embeddings", out var share) && share.ValueKind == JsonValueKind.False)
            throw new NotSupportedException(Incomplete);
        long vocabulary = Shape(root + "embeddings.word_embeddings.weight", 2)[0];
        Matrix(head.Output(root) + ".weight", vocabulary, hidden);
        EncoderBias(head.Bias, vocabulary);
        return checked((int)vocabulary);
    }

    private long EncoderLinear(string name, long input, long? expected = null)
    {
        var shape = Shape(name + ".weight", 2);
        if (shape[1] != input || expected.HasValue && shape[0] != expected)
            throw new NotSupportedException(Incomplete);
        EncoderBias(name + ".bias", shape[0]);
        return shape[0];
    }

    private void EncoderNorm(string name, long width)
    {
        if (Shape(name + ".weight", 1)[0] != width) throw new NotSupportedException(Incomplete);
        EncoderBias(name + ".bias", width);
    }

    private void EncoderBias(string name, long size)
    {
        if (Has(name) && Shape(name, 1)[0] != size) throw new NotSupportedException(Incomplete);
    }
}
