using System.Text.Json.Serialization;

namespace InfiniteGPU.Pipelines.Text;

internal readonly record struct TokenEntity(string Entity, float Score, string Word, int Start, int End);
internal readonly record struct MaskPrediction(float Score, long Token,
    [property: JsonPropertyName("token_str")] string TokenString, string Sequence);
internal readonly record struct AnswerSpan(string Answer, int Start, int End);
internal sealed record LabelDistribution(string Sequence, string[] Labels, float[] Scores);
