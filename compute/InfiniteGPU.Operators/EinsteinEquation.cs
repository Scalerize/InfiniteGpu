namespace InfiniteGPU.Compute.Operators;

/// <summary>Parses an Einstein summation once. Shape inspection and executable regions use the same labels.</summary>
public sealed class EinsteinEquation : IEquatable<EinsteinEquation>
{
    private const int Ellipsis = 128;
    private const int MaxRank = 256;
    private readonly string[] _terms;
    private readonly string? _result;
    public string Expression { get; }
    public int Arity => _terms.Length;

    public EinsteinEquation(string expression)
    {
        if (expression is not { Length: <= 65536 }) throw Invalid();
        Expression = expression.Replace(" ", string.Empty, StringComparison.Ordinal);
        int arrow = Expression.IndexOf("->", StringComparison.Ordinal);
        _terms = (arrow < 0 ? Expression : Expression[..arrow]).Split(',');
        if (arrow >= 0) _result = Expression[(arrow + 2)..];

        Span<int> uses = stackalloc int[128];
        uses.Clear();
        foreach (string term in _terms) Validate(term, uses, output: false);
        if (_result != null) Validate(_result, uses, output: true);
    }

    public bool Equals(EinsteinEquation? other) => other?.Expression == Expression;
    public override bool Equals(object? other) => other is EinsteinEquation equation && Equals(equation);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Expression);

    // A pure product requires no reduction. Keeping it as Mul also preserves the sign of a zero.
    public (string Left, string Right, string Output)? ProductAxes()
    {
        if (_terms is not [var a, var b] || a.Contains('.') || b.Contains('.') ||
            a.Distinct().Count() != a.Length || b.Distinct().Count() != b.Length) return null;
        string output;
        if (_result == null)
        {
            if (a.Intersect(b).Any()) return null;
            output = string.Concat((a + b).Order());
        }
        else output = _result;
        return a.All(output.Contains) && b.All(output.Contains) ? (a, b, output) : null;
    }

    private static void Validate(string term, Span<int> uses, bool output)
    {
        bool ellipsis = false;
        for (int i = 0; i < term.Length; ++i)
        {
            char label = term[i];
            if (label == '.' && !ellipsis && term.AsSpan(i).StartsWith("...", StringComparison.Ordinal))
            {
                if (output && uses[0] == 0) throw Invalid();
                uses[0]++;
                ellipsis = true;
                i += 2;
            }
            else
            {
                if (!char.IsAsciiLetter(label)) throw Invalid();
                if (output && uses[label] == 0) throw Invalid();
                uses[label] = output ? 0 : uses[label] + 1;
            }
        }
        if (term.Length - (ellipsis ? 3 : 0) > MaxRank) throw Invalid();
    }

    /// <summary>PyTorch right-aligns ellipsis axes and may contract them. ONNX requires a fixed width.</summary>
    public Layout Resolve(IReadOnlyList<long[]> inputs, bool torch = false)
    {
        if (inputs.Count != Arity) throw Invalid();
        int spread = -1;
        for (int i = 0; i < Arity; i++)
        {
            if (inputs[i] is not { Length: <= MaxRank } dims) throw Invalid();
            int extra = dims.Length - _terms[i].Length;
            if (!_terms[i].Contains('.'))
            {
                if (extra != 0) throw Invalid();
                continue;
            }
            int width = extra + 3;
            if (width < 0 || !torch && spread >= 0 && spread != width) throw Invalid();
            spread = Math.Max(spread, width);
        }
        if (!torch && spread >= 0 && _result != null && !_result.Contains('.')) throw Invalid();
        int length = Ellipsis + Math.Max(0, spread);
        var sizes = new long[length];
        var counts = new int[length];
        var last = new int[length];
        var diagonal = new long[length];
        var terms = new string[Arity];
        for (int i = 0; i < terms.Length; ++i)
        {
            var dims = inputs[i];
            string term = Expand(_terms[i], dims.Length - _terms[i].Length + 3, spread);
            terms[i] = term;
            for (int axis = 0; axis < dims.Length; ++axis)
            {
                int label = term[axis];
                long value = dims[axis];
                if (value < 0 || last[label] == i + 1 && value != diagonal[label]) throw Invalid();
                last[label] = i + 1;
                diagonal[label] = value;
                if (counts[label]++ == 0 || sizes[label] == 1) sizes[label] = value;
                else if (value != 1 && value != sizes[label]) throw Invalid();
            }
        }

        string output = _result == null
            ? Expand("...", spread, spread) + string.Concat(Enumerable.Range(0, Ellipsis)
                .Where(c => counts[c] == 1).Select(c => (char)c))
            : Expand(_result, spread, spread);
        if (output.Length > MaxRank) throw Invalid();
        foreach (char label in output) last[label] = Arity + 1;
        var shape = Array.ConvertAll(output.ToCharArray(), c => sizes[c]);
        var (work, peak) = Estimate(inputs, terms, last);
        string canonical = torch && spread > 0
            ? Encode(terms, output, counts, spread)
            : Expression;
        return new(shape, work, peak, canonical);
    }

    private static string Expand(string term, int width, int spread)
    {
        int position = term.IndexOf('.');
        if (position < 0) return term;
        string axes = width <= 0 ? string.Empty : string.Create(width, Ellipsis + spread - width,
            static (span, first) => { for (int i = 0; i < span.Length; i++) span[i] = (char)(first + i); });
        return string.Concat(term.AsSpan(0, position), axes.AsSpan(), term.AsSpan(position + 3));
    }

    private static string Encode(string[] terms, string output, int[] counts, int spread)
    {
        const string labels = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        char[] free = [.. labels.Where(c => counts[c] == 0).Take(spread)];
        if (free.Length != spread) throw new NotSupportedException("Too many contraction axes.");
        return string.Create(terms.Sum(t => t.Length) + terms.Length + 1 + output.Length,
            (terms, output, free), static (span, state) =>
            {
                int pos = 0;
                foreach (string term in state.terms)
                {
                    foreach (char c in term) span[pos++] = c < Ellipsis ? c : state.free[c - Ellipsis];
                    span[pos++] = ',';
                }
                span[pos - 1] = '-';
                span[pos++] = '>';
                foreach (char c in state.output) span[pos++] = c < Ellipsis ? c : state.free[c - Ellipsis];
            });
    }

    // Follow the left-to-right contraction order. A label can disappear once no subsequent operand
    // or output needs it. Saturation prevents an excessive intermediate from wrapping into a small budget.
    private static (long Work, long Peak) Estimate(IReadOnlyList<long[]> inputs, string[] terms, int[] last)
    {
        var active = new long[last.Length];
        long work = 0, peak = 0;
        for (int i = 0; i < terms.Length; i++)
        {
            for (int j = 0; j < terms[i].Length; j++)
            {
                int label = terms[i][j];
                active[label] = Math.Max(active[label], inputs[i][j]);
            }
            long pairs = 1, remaining = 1;
            for (int label = 0; label < active.Length; ++label)
            {
                if (active[label] == 0) continue;
                pairs = Multiply(pairs, active[label]);
                if (last[label] == i + 1) active[label] = 0;
                else remaining = Multiply(remaining, active[label]);
            }
            if (i > 0 || terms.Length == 1 || pairs != remaining)
            {
                long add = Multiply(pairs, i == 0 ? 1 : 2);
                work = work > long.MaxValue - add ? long.MaxValue : work + add;
            }
            peak = Math.Max(peak, remaining);
        }
        return (work, peak);

        static long Multiply(long a, long b) => a > long.MaxValue / b ? long.MaxValue : a * b;
    }

    public readonly record struct Layout(long[] Dimensions, long Work, long LargestIntermediate, string Canonical);
    private static InvalidDataException Invalid() => new("Invalid contraction labels, operand shapes or output.");
}
