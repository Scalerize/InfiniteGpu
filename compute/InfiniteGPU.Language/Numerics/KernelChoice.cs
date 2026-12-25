using System.Diagnostics;

namespace InfiniteGPU.Language.Numerics;

/// <summary>One worker runs its stage serially. Time real calls in interleaved pairs to limit warm-up bias.</summary>
internal sealed class KernelChoice
{
    private const int Pairs = 5;
    private readonly long[] _normal = new long[Pairs], _alternative = new long[Pairs];
    private int _observations;
    internal bool Selected { get; private set; }
    internal bool Decided => _observations >= 2 + 2 * Pairs;
    internal bool TestingFirst => _observations == 1;
    internal int Remaining => 2 + 2 * Pairs - _observations;
    internal bool AlternativeAt(int offset) => (_observations + offset) % 4 is 1 or 2;

    internal bool Begin(out long start)
    {
        if (Decided)
        {
            start = 0;
            return Selected;
        }
        start = Stopwatch.GetTimestamp();
        return AlternativeAt(0);
    }

    internal void End(long start)
    {
        if (start != 0) Register(Stopwatch.GetTimestamp() - start);
    }

    internal void Reject()
    {
        Selected = false;
        _observations = 2 + 2 * Pairs;
    }

    internal void Register(long ticks)
    {
        if (Decided) return;
        int n = _observations++;
        if (n < 2) return;
        var samples = n % 4 is 1 or 2 ? _alternative : _normal;
        int pair = (n - 2) / 2;
        samples[pair] = ticks;
        if ((n & 1) == 0) return;
        // A clear regression need not be paid five times. Otherwise require a repeatable median win.
        if (pair == 1 && _alternative[0] > _normal[0] * 1.25 && _alternative[1] > _normal[1] * 1.25)
        {
            Reject();
            return;
        }
        int losses = 0;
        for (int i = 0; i <= pair; i++) if (_alternative[i] >= _normal[i]) losses++;
        if (losses >= 2)
        {
            Reject();
            return;
        }
        if (!Decided) return;
        Span<double> ratio = stackalloc double[Pairs];
        for (int i = 0; i < Pairs; i++) ratio[i] = (double)_alternative[i] / Math.Max(1L, _normal[i]);
        ratio.Sort();
        Array.Sort(_normal);
        Array.Sort(_alternative);
        // Reject noisy wins caused by a single outlier or drifting CPU frequency.
        Selected = ratio[Pairs / 2] < 0.96 && _alternative[Pairs / 2] < _normal[Pairs / 2] * 0.96;
    }
}
