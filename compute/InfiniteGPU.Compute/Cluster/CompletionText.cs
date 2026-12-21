namespace InfiniteGPU.Compute.Cluster;

/// <summary>Track generated IDs separately from visible text, including EOS and matched stop tokens in usage.</summary>
public sealed class CompletionText(int capacity, IReadOnlyList<string>? stop, Func<IEnumerable<int>, string> decode)
{
    private readonly List<int> _generated = new(capacity);
    private string? _decoded;
    public int Count { get; private set; }
    public bool Matched { get; private set; }
    public int? EndTokenId { get; private set; }
    public string FinishReason => Matched || EndTokenId.HasValue ? "stop" : "length";

    public bool Append(int token, bool terminal = false)
    {
        if (Matched || EndTokenId.HasValue || Count >= capacity)
            throw new InvalidOperationException("The completion already ended.");
        Count++;
        if (terminal)
        {
            // Count EOS/EOT in model usage but never pass it to the text decoder. The terminal
            // token can be the first prediction, including for tokenizers that do not mark it special.
            EndTokenId = token;
            return true;
        }
        _generated.Add(token);
        _decoded = null;
        if (stop == null) return false;
        var current = Text;
        var earliest = int.MaxValue;
        foreach (var marker in stop)
        {
            int index = current.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0 && index < earliest) earliest = index;
        }
        if (earliest == int.MaxValue) return false;
        _decoded = current[..earliest];
        Matched = true;
        return true;
    }

    public string Text => _decoded ??= _generated.Count == 0 ? "" : decode(_generated);

    public string StreamingPrefix(bool final)
    {
        var current = Text;
        if (final) return current;
        // Byte-level tokenizers can leave a trailing replacement character until the next UTF-8 bytes arrive.
        var stable = current.AsSpan().TrimEnd('\uFFFD');
        int retained = 0;
        if (stop != null)
            foreach (var marker in stop)
            {
                for (int length = Math.Min(marker.Length - 1, stable.Length); length > retained; --length)
                    if (stable.EndsWith(marker.AsSpan(0, length), StringComparison.Ordinal))
                    {
                        retained = length;
                        break;
                    }
            }
        return current[..(stable.Length - retained)];
    }
}
