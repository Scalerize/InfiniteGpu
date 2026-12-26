using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Templates.Application;

/// <summary>Estimate independent encoder windows before admission using the same UTF-8 token
/// allowance as prompt planning. Only the worker opens the repository tokenizer.</summary>
internal readonly record struct TextInputBudget(int Longest, int Windows, long ActivationBytes)
{
    internal int DecoderWindows { get; init; }
    internal long ProjectedBytes { get; init; }

    internal static TextInputBudget? Measure(PipelineNetwork? network, string? task, BoundInputs inputs,
        int maximum, int branches)
    {
        if (network?.Family == PipelineFamily.Sequence && task == "text2text-generation")
            return Sequence(network, inputs, maximum, branches);
        if (network == null) return null;
        bool classifier = network.SequenceClassifier != null;
        if (classifier && task is not ("text-classification" or "zero-shot-classification")) return null;
        if (!classifier && (network.TextEncoder == null && network.SequenceTables is not { EncoderOnly: true } ||
            task is not ("feature-extraction" or "sentence-similarity" or "text-classification" or "token-classification" or "fill-mask")))
            return null;
        var encoder = network.TextEncoder;
        int limit = encoder?.Capacity(network.Positions, maximum) ?? Math.Min(network.Positions, maximum);
        int sequence = 1, count = 1;
        long bytes = 0;
        foreach (var row in inputs.Items)
        {
            int left = Length("text");
            if (left == 0) return null;
            var windows = task == "zero-shot-classification" ? default : Single(left);
            if (task == "zero-shot-classification")
            {
                if (!row.TryGetValue("labels", out var labels) || labels.ValueKind != JsonValueKind.Array ||
                    labels.GetArrayLength() == 0) return null;
                foreach (var label in labels.EnumerateArray())
                {
                    if (label.ValueKind != JsonValueKind.String) return null;
                    // EncoderInputs repeats a hypothesis plus up to four separators in every
                    // window. Without the private tokenizer keep at least one source token.
                    int fixedRows = checked(4 + "This example is ."u8.Length + Encoding.UTF8.GetByteCount(label.GetString()!));
                    windows += TextWindows.Single(left, limit, Math.Min(limit - 1, fixedRows));
                }
            }
            else if (task == "sentence-similarity")
            {
                int right = Length("other");
                if (right == 0) return null;
                windows = encoder is { PairScore: true }
                    ? TextWindows.Pair(left, right, limit, 3, out _, out _)
                    : windows + Single(right);
            }
            sequence = Math.Max(sequence, windows.Longest);
            count = Math.Max(count, (int)Math.Min(int.MaxValue, windows.Count));
            bytes = Math.Max(bytes, windows.TransferBytes(network.Width, branches, classifier ? 2 : 1));

            int Length(string field) => row.TryGetValue(field, out var item) && item.ValueKind == JsonValueKind.String
                ? Encoding.UTF8.GetByteCount(item.GetString()!) : 0;
        }
        return new(sequence, count, bytes);

        TextWindows Single(int length)
        {
            if (encoder != null || classifier) return TextWindows.Single(length, limit);
            int tokens = ModelRuns.TextPromptLimit(length);
            var layout = SourceLayout.ForTokens(tokens, limit);
            // Only a non-terminal source window appends an extra EOS row.
            return new(layout.Windows, tokens + (long)layout.Windows - 1, layout.Rows(0, limit));
        }
    }

    // One output budget per input, even when the encoder needs several windows.
    // The projected file headers give exact lengths once the first worker has tokenized the input.
    private static TextInputBudget Sequence(PipelineNetwork network, BoundInputs inputs, int maximum, int branches)
    {
        int limit = Math.Min(network.Positions, maximum);
        int longest = 0, count = 0, total = 0;
        long largest = 0, bytes = 0;
        foreach (var row in inputs.Items)
        {
            var layout = SourceLayout.ForTokens(ModelRuns.PromptLimit(row), limit);
            long size = layout.Bytes(network.Width, limit, Math.Min(branches, layout.Windows));
            longest = Math.Max(longest, layout.Rows(0, limit));
            count = Math.Max(count, layout.Windows);
            largest = Math.Max(largest, size);
            total = checked(total + layout.Windows);
            bytes = checked(bytes + size);
        }
        return new(longest, count, largest) { DecoderWindows = total, ProjectedBytes = bytes };
    }
}
