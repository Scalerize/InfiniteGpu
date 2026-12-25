using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Single-worker greedy decoding for both absolute and relative stacks.
/// The same token roles and restrictions are resolved by the cooperative decoder.</summary>
internal sealed record ConditionalPrediction(GenerationSettings Settings, IReadOnlyList<int?> Prefix)
{
    internal delegate Tensor Predict(long token, int position, Tensor encoded, DecoderMemory cache);

    internal static ConditionalPrediction Read(StageContext stage, int vocabulary, int capacity,
        GenerationSettings? embedded = null)
    {
        var config = embedded ?? Configuration.Read<GenerationSettings>(stage.Model);
        var overrides = Configuration.ReadOrDefault<GenerationSettings>(stage.Model, "generation_config.json");
        var settings = overrides.WithTextDefaults(config);
        return new(settings, settings.SpeechPrefix(0, vocabulary, capacity, null));
    }

    internal long[] Run(Tensor encoded, Predict predict, int layers, int maxPositions, int eos, int limit, CancellationToken ct)
    {
        if (Prefix.Count < 1 || Prefix.Count > maxPositions || Prefix[0] == null || limit < 1)
            throw new InvalidDataException("Invalid decoder prefix or target capacity.");
        int capacity = (int)Math.Min((long)limit + Prefix.Count - 1, maxPositions);
        var restrictions = new DecoderRestrictions(Settings, null, capacity);
        using var cache = new DecoderMemory(layers, capacity);
        var result = new List<long>();
        long current = Prefix[0]!.Value;
        for (int position = 0; position < capacity; position++)
        {
            ct.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var logits = predict(current, position, encoded, cache);
            restrictions.Observe(current);
            if (position + 1 < Prefix.Count)
            {
                current = Prefix[position + 1] ?? Automatic(logits);
                continue;
            }
            current = restrictions.Select(logits, result.Count == 0);
            if (current == eos) break;
            result.Add(current);
        }
        return result.ToArray();
    }

    private long Automatic(Tensor logits)
    {
        if (Settings.Languages is not { Count: > 0 } languages) return logits.argmax().item<long>();
        var tokens = languages.Values.Select(x => (long)x).ToArray();
        long index = logits.index_select(0, tensor(tokens)).argmax().item<long>();
        return tokens[index];
    }
}
