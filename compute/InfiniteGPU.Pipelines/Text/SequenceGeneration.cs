using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal interface ISequenceModel
{
    int Positions { get; }
    int Layers { get; }
    int Width { get; }
    int Eos { get; }
    Tensor Embed(long[] input);
    Tensor Encode(Tensor hidden);
    long[] Generate(Tensor encoded, int limit);
}

internal sealed class SequenceGeneration(StageContext stage, ISequenceModel model)
{
    internal PipelineReply Run()
    {
        bool generation = stage.Task == "text2text-generation";
        int terminal = checked(model.Layers + 1);
        // Legacy embedding jobs kept an extra terminal block for the unused decoder.
        if (!generation && stage.Parameters.Partition is { } partition &&
            checked(partition.Stages[^1].First + partition.Stages[^1].Count) == terminal) terminal--;
        if (stage.Last != stage.Runs(terminal)) throw new InvalidDataException("Invalid encoder-decoder layout.");
        if (!stage.First && !stage.Last)
            return ActivationStream.TransformRows(stage, model.Width, Math.Min(stage.Limits.MaxEmbeddingTokens, model.Positions), model.Encode);
        using var paired = PairedTextSource.Open(stage);
        using var tokenizer = paired == null || stage.Last ? new CheckpointTokenizer(stage.Model, stage.Directory) : null;
        using var input = stage.First ? null : new ActivationStream(stage, false);
        using var output = stage.Last ? null : new ActivationStream(stage, true);
        int limit = Math.Min(model.Positions, stage.Limits.MaxEmbeddingTokens);
        int budget = stage.Parameters.Pipeline.MaxNewTokens;
        int units = 0;
        var generated = new List<long>();
        var embeddings = new List<float[]>();
        foreach (var key in stage.Task == "sentence-similarity" ? new[] { "text", "other" } : ["text"])
        {
            var source = paired?.Ids(stage.Text(key), model.Eos) ?? tokenizer!.Ids(stage.Text(key), true);
            if (limit < 2 || source.Length == 0) throw new InvalidDataException("No text context.");
            var windows = SourceLayout.ForTokens(source.Length, limit);
            if (generation) _ = SourceLayout.OutputTokens(budget, windows.Windows);
            units = checked(units + source.Length);
            var vector = generation || !stage.Last ? null : zeros(model.Width);
            for (int first = 0, index = 0; first < source.Length; index++)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var scope = NewDisposeScope();
                bool last = index + 1 == windows.Windows;
                int take = last ? windows.LastRows : limit - 1;
                long[] ids = last ? source[first..] : [.. source.AsSpan(first, take), model.Eos];
                var hidden = input == null ? model.Embed(ids) :
                    input.ReadBounded(ActivationLimit.Floats(3, ids.Length, model.Width))[0];
                if (hidden.dtype != ScalarType.Float32 || !hidden.shape.AsSpan().SequenceEqual([1L, ids.Length, model.Width]))
                    throw new InvalidDataException("Invalid encoder state.");
                var encoded = model.Encode(hidden);
                if (output != null) output.Write(encoded);
                else if (vector is not null) vector.add_(encoded.narrow(1, 0, take).sum([0, 1]));
                else
                {
                    int tokens = SourceLayout.OutputTokens(budget - generated.Count, windows.Windows - index);
                    generated.AddRange(model.Generate(encoded, tokens));
                }
                first += take;
            }
            if (vector is not null) embeddings.Add(Neural.Floats(Neural.Unit(vector)));
        }
        input?.ExpectEnd();
        if (!stage.Last) return new(Format: "igpa");
        if (generation)
            return new(Text: tokenizer!.Decode(generated).Trim(), InputUnits: units, OutputUnits: Math.Max(1, generated.Count));
        if (embeddings.Count == 1) return PipelineReply.Data(embeddings[0], units);
        var score = (tensor(embeddings[0]) * tensor(embeddings[1])).sum().clamp(-1, 1).item<float>();
        return PipelineReply.Data(new Similarity(score), units);
    }
}
