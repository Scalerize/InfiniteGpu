using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

/// <summary>One externally visible transcription per input, one independent decoder
/// history and accounting record per encoder window.</summary>
internal static class ConditionalGeneration
{
    internal static int[] Windows(ClusterJob job, MediaInput[] inputs, string[] languages)
    {
        if (inputs.Length != job.SequenceCount || inputs.Length != languages.Length ||
            job.Model.Config.CrossAttention is not { } source)
            throw new InvalidDataException("Mismatched encoder items.");
        int[] counts = new int[inputs.Length];
        long selected = 0;
        int window = 0;
        for (int i = 0; i < inputs.Length; ++i)
        {
            var actual = source.Layout(inputs[i].Bytes, inputs[i].Parts, inputs[i].Layout.Width);
            counts[i] = actual.Windows;
            if (source.VariableRows)
            {
                if (job.WindowsByItem![i] != counts[i] || languages[i].Length != 0)
                    throw new InvalidDataException("Unexpected text window count or prompt.");
                for (int j = 0; j < counts[i]; ++j)
                    if (job.SourceRowsByWindow![window++] != actual.Rows(j, source.SourceRows))
                        throw new InvalidDataException("The text input does not match the reserved encoder rows.");
            }
            if (!string.IsNullOrEmpty(languages[i])) selected += counts[i];
        }
        if (counts.Sum(x => (long)x) != job.SourceWindows || selected != job.ExplicitLanguageWindows)
            throw new InvalidDataException("Unexpected encoder window count.");
        return counts;
    }

    internal static async Task<(string Text, GenerationUsage Usage)> RunAsync(DecoderPipeline pipeline, ClusterJob job,
        IDecoderTokenizer tokenizer, int[][] ids, int[] windows, Func<ClusterProgress, bool, Task> progress,
        CancellationToken ct)
    {
        var config = job.Model.Config;
        int n = job.SourceWindows;
        int capacity = job.MaximumOutputSteps();
        var lengths = new int[n];
        var prefix = new int[n];
        var reasons = new string[n];
        var terminal = new int?[n];
        var answers = new string[ids.Length];
        int sequence = 0, completed = 0;
        for (int row = 0; row < ids.Length; row++)
        {
            var transcripts = new string[windows[row]];
            var combined = config.CrossAttention!.VariableRows ? new List<int>() : null;
            for (int window = 0; window < transcripts.Length; window++, sequence++)
            {
                int limit = combined == null ? job.MaxNewTokens :
                    SourceLayout.OutputTokens(job.MaxNewTokens - combined.Count, transcripts.Length - window);
                var output = new CompletionText(limit, null, tokenizer.Decode);
                await foreach (var token in pipeline.GenerateConditionedAsync(ids[row], limit, ct, job.SourceRowsByWindow?[sequence]))
                {
                    bool end = output.Append(token.Id, config.IsEnd(token.Id));
                    if (!end) combined?.Add(token.Id);
                    completed++;
                    if (!end && output.Count < limit)
                        await progress(new("inference", completed, capacity, pipeline.Version), false);
                }
                if (output.Count == 0) throw new InvalidDataException("Missing conditional result.");
                lengths[sequence] = output.Count;
                prefix[sequence] = ids[row].Length;
                reasons[sequence] = output.FinishReason;
                terminal[sequence] = output.EndTokenId;
                if (combined == null) transcripts[window] = output.Text.Trim();
                if (job.JsonLines && combined == null) completed += job.MaxNewTokens - output.Count;
                if (job.JsonLines && combined != null && window + 1 == transcripts.Length)
                    completed = checked((row + 1) * (job.MaxNewTokens - 1) + sequence + 1);
                await progress(new("inference", completed, capacity, pipeline.Version), sequence == n - 1);
            }
            answers[row] = combined == null ? string.Join(' ', transcripts).Trim() :
                combined.Count == 0 ? "" : tokenizer.Decode(combined).Trim();
        }
        if (sequence != n) throw new InvalidDataException("Incomplete conditional result.");
        return (job.JsonLines ? JsonSerializer.Serialize(answers) : answers[0],
            new(prefix.Sum(), lengths, reasons, prefix, terminal));
    }
}
