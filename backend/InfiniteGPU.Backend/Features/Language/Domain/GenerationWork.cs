using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Physical decoder work. The generation receipt and the customer's usage
/// retain only the original prompts and the tokens returned to the caller.</summary>
internal readonly record struct GenerationWork(long Positions, long Calls, long Generated)
{
    // Keep the units of the unsplit text pipeline. Intermediate EOS markers, decoder start tokens
    // and forced prefixes are internal work. The original source includes its own final EOS.
    internal static (int Input, int Output) Units(ClusterJob job, GenerationUsage? usage)
    {
        if (usage == null) return default;
        if (job.WindowsByItem is not { } counts)
            return (usage.PromptTokens, usage.GeneratedTokens.Sum());

        if (job.SourceRowsByWindow is not { } rows || usage.EndTokenIds is not { } ends ||
            rows.Length != ends.Length || usage.GeneratedTokens.Length != rows.Length)
            throw new InvalidDataException("Incomplete text window counters.");
        int output = 0, offset = 0;
        foreach (int windows in counts)
        {
            int length = 0;
            for (int i = 0; i < windows; i++, offset++)
                length = checked(length + usage.GeneratedTokens[offset] - (ends[offset].HasValue ? 1 : 0));
            output = checked(output + Math.Max(1, length));
        }
        return (checked(rows.Sum() - rows.Length + counts.Length), output);
    }

    internal static GenerationWork Measure(ClusterJob job, GenerationUsage receipt)
    {
        var shape = job.Model.Config.Shape;
        var jobSize = job.Workload;
        var prompts = receipt.PromptTokensBySequence;
        if (receipt.GeneratedTokens?.Length != job.DecoderSequences ||
            prompts != null && prompts.Length != job.DecoderSequences)
            throw new InvalidDataException("Inconsistent sequence count.");
        if (prompts == null)
        {
            if (job.SourceWindows > 0 || ContextReplay.Boundary(shape, jobSize) < int.MaxValue)
                throw new InvalidDataException("This decoder requires individual prompt lengths.");
            long outputs = receipt.GeneratedTokens.Sum(n => (long)n);
            return new(receipt.PromptTokens + outputs - job.DecoderSequences, 0, outputs);
        }

        var sourceTransfer = job.Source();
        long inputs = 0, generated = 0, replayed = 0, calls = sourceTransfer.Calls + sourceTransfer.ExtraCalls;
        for (int i = 0; i < prompts.Length; ++i)
        {
            int prompt = prompts[i], output = receipt.GeneratedTokens[i];
            if (prompt < 1 || shape.CrossAttention is { } source && source.PrefixTokens != prompt ||
                output < 1 || output > job.MaxNewTokens ||
                (long)prompt + output - 1 > jobSize.ContextTokens)
                throw new InvalidDataException("Generation exceeds sequence limits.");
            var replay = ContextReplay.For(shape, jobSize, prompt, output);
            inputs += prompt;
            generated += output;
            replayed += replay.Positions;
            calls += 1L + (prompt - 1) / jobSize.ChunkTokens + output + replay.Calls;
        }
        if (inputs != receipt.PromptTokens) throw new InvalidDataException("Inconsistent prompt length.");
        return new(inputs + generated - job.DecoderSequences + replayed, calls, generated);
    }
}
