using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Speech;

/// <summary>Token roles and generation restrictions shared by local and cooperatively decoded sequences.</summary>
public sealed record GenerationSettings
{
    public int? DecoderStartTokenId { get; init; }
    public int? ForcedBosTokenId { get; init; }
    public int? NoRepeatNgramSize { get; init; }
    public int?[][]? ForcedDecoderIds { get; init; }
    public int? NoTimestampsTokenId { get; init; }
    [JsonPropertyName("lang_to_id")] public Dictionary<string, int>? Languages { get; init; }
    [JsonPropertyName("task_to_id")] public Dictionary<string, int>? Tasks { get; init; }
    public int[]? SuppressTokens { get; init; }
    public int[]? BeginSuppressTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[][]? BadWordsIds { get; init; }

    public int RequiredHistory(int capacity, int? fallbackOrder = null)
    {
        int order = NoRepeatNgramSize ?? fallbackOrder ?? 0;
        if (order < 0 || capacity < 1) throw new InvalidDataException("Invalid decoder generation limits.");
        int recent = 0;
        foreach (var phrase in BadWordsIds ?? [])
        {
            if (phrase is not { Length: > 0 }) throw new InvalidDataException("Empty forbidden token sequence.");
            recent = Math.Max(recent, phrase.Length - 1);
        }
        return order > 0 && order <= capacity ? capacity : Math.Min(recent, capacity);
    }

    public GenerationSettings WithRolesFrom(GenerationSettings fallback) => this with
    {
        Languages = Languages ?? fallback.Languages,
        Tasks = Tasks ?? fallback.Tasks,
        NoTimestampsTokenId = NoTimestampsTokenId ?? fallback.NoTimestampsTokenId,
        BadWordsIds = BadWordsIds ?? fallback.BadWordsIds
    };

    // Text decoders share a fixed prefix, including the target-language marker
    // when the checkpoint declares one. Never import sampling or length defaults.
    public GenerationSettings WithTextDefaults(GenerationSettings defaults)
    {
        int? begin = ForcedBosTokenId ?? defaults.ForcedBosTokenId;
        return new()
        {
            DecoderStartTokenId = DecoderStartTokenId ?? defaults.DecoderStartTokenId,
            ForcedBosTokenId = begin,
            ForcedDecoderIds = begin == null ? null : [[1, begin]],
            NoRepeatNgramSize = NoRepeatNgramSize ?? defaults.NoRepeatNgramSize,
            BadWordsIds = BadWordsIds ?? defaults.BadWordsIds,
            BeginSuppressTokens = BeginSuppressTokens ?? defaults.BeginSuppressTokens,
            SuppressTokens = SuppressTokens ?? defaults.SuppressTokens
        };
    }

    // Null designates an automatic language slot, chosen from the checkpoint's declared language IDs.
    public int?[] SpeechPrefix(int startToken, int vocabulary, int capacity, string? language)
    {
        var languages = SpeechLanguages.Tokens(Languages, vocabulary);
        var prefix = new List<int?> { DecoderStartTokenId ?? startToken };
        foreach (var pair in ForcedDecoderIds ?? [])
        {
            if (pair is not { Length: 2 } || pair[0] != prefix.Count)
                throw new InvalidDataException("Invalid decoder prefix.");
            prefix.Add(pair[1]);
        }
        int? selected = null;
        if (language != null)
        {
            if (languages == null || !languages.TryGetValue(SpeechLanguages.Code(language), out int token))
                throw new InvalidDataException("The selected checkpoint does not contain this language.");
            selected = token;
        }
        if (languages != null)
        {
            if (prefix.Count == 1 || prefix[1] is { } first && !languages.ContainsValue(first))
                prefix.Insert(1, selected);
            else if (selected.HasValue) prefix[1] = selected;
        }
        if (Tasks is { } tasks && tasks.TryGetValue("transcribe", out int task) &&
            !prefix.Any(id => id.HasValue && tasks.ContainsValue(id.Value)))
            prefix.Insert(languages == null ? 1 : 2, task);
        if (NoTimestampsTokenId is { } noTime && !prefix.Contains(noTime)) prefix.Add(noTime);
        if (prefix.Count > capacity || prefix.Any(token => token < 0 || token >= vocabulary))
            throw new InvalidDataException("Speech decoder prefix exceeds the model's capacity or vocabulary.");
        return prefix.ToArray();
    }
}
