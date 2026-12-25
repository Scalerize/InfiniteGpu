using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Speech;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Apply generation constraints to the same CPU logits as greedy decoding. Forced
/// language and start tokens count toward repeated n-grams, even when hidden from output.</summary>
internal sealed class DecoderRestrictions
{
    private readonly GenerationSettings _settings;
    private readonly int _order;
    private readonly long[]? _history;
    private int _length, _next;

    internal DecoderRestrictions(GenerationSettings settings, int? modelOrder, int capacity)
    {
        _settings = settings;
        _order = settings.NoRepeatNgramSize ?? modelOrder ?? 0;
        if (_order < 0 || settings.NoTimestampsTokenId < 0)
            throw new InvalidDataException("Invalid decoder generation limits.");
        int history = settings.RequiredHistory(capacity, modelOrder);
        if (history > 0) _history = new long[history];
    }

    internal void Observe(long token)
    {
        if (_history == null) return;
        _history[_next] = token;
        if (++_next == _history.Length) _next = 0;
        if (_length < _history.Length) _length++;
    }

    internal long Select(Tensor logits, bool first)
    {
        if (_history == null && _settings.BadWordsIds is not { Length: > 0 } && _settings.SuppressTokens is not { Length: > 0 } &&
            (!first || _settings.BeginSuppressTokens is not { Length: > 0 }) && _settings.NoTimestampsTokenId == null)
            return logits.argmax().item<long>();

        using var scope = NewDisposeScope();
        var values = logits.is_cpu() && logits.dtype == ScalarType.Float32 && logits.is_contiguous()
            ? logits : logits.cpu().to_type(ScalarType.Float32).contiguous();
        var scores = MemoryMarshal.Cast<byte, float>(values.bytes);
        foreach (int id in _settings.SuppressTokens ?? []) Suppress(scores, id);
        foreach (var phrase in _settings.BadWordsIds ?? [])
            if (Matches(phrase.AsSpan(0, phrase.Length - 1))) Suppress(scores, phrase[^1]);
        if (first)
            foreach (int id in _settings.BeginSuppressTokens ?? []) Suppress(scores, id);
        if (_settings.NoTimestampsTokenId is int last && last < scores.Length)
            scores[last..].Fill(float.NegativeInfinity);
        if (_order > 0 && _history != null && _length >= _order) Repeats(scores, _history.AsSpan(0, _length));
        int next = checked((int)values.argmax().item<long>());
        if (!float.IsFinite(scores[next])) throw new InvalidDataException("No valid decoder token remains.");
        return next;
    }

    // A phrase of length n needs only the last n - 1 token IDs. Suppressing
    // an isolated padding token requires no history, even on a long request.
    private bool Matches(ReadOnlySpan<int> prefix)
    {
        if (prefix.Length > _length) return false;
        int position = _next - prefix.Length;
        if (position < 0) position += _history!.Length;
        foreach (int token in prefix)
        {
            if (_history![position] != token) return false;
            if (++position == _history.Length) position = 0;
        }
        return true;
    }

    private void Repeats(Span<float> scores, ReadOnlySpan<long> tokens)
    {
        if (_order == 1)
        {
            foreach (long id in tokens) Suppress(scores, id);
            return;
        }
        var suffix = tokens[^(_order - 1)..];
        // Search all earlier occurrences, including overlaps. The last occurrence has no
        // successor yet and must not suppress the token currently being selected.
        while (tokens.Length >= _order)
        {
            int index = tokens[..^1].IndexOf(suffix);
            if (index < 0) break;
            Suppress(scores, tokens[index + suffix.Length]);
            tokens = tokens[(index + 1)..];
        }
    }

    private static void Suppress(Span<float> scores, long token)
    {
        if ((ulong)token >= (ulong)scores.Length)
            throw new InvalidDataException("Decoder suppression token outside the vocabulary.");
        scores[(int)token] = float.NegativeInfinity;
    }
}
