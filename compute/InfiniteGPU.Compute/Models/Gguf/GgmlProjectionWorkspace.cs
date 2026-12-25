using System.Diagnostics;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>One serial CPU stage may reuse the tile reserved for a device copy. The raw read
/// buffer and the FP32 matrix tile remain available to every non-cached projection.</summary>
public sealed class GgmlProjectionWorkspace
{
    private const int Pairs = 5;
    private const int PackingPasses = 10;
    private const double FirstTrialSeconds = .020;
    internal const int WarmCalls = 2 + 2 * Pairs;
    internal const int FirstSample = WarmCalls - Pairs + 1;
    private readonly Dictionary<GgmlTableLayout, long> _savings = [];
    private readonly int _limit, _steps;
    private readonly double _tolerance;
    private byte[]? _storage;
    internal Lock Gate { get; } = new();
    internal int UsedBytes { get; private set; }

    internal GgmlProjectionWorkspace(int limit, int steps, double tolerance)
        => (_limit, _steps, _tolerance) = (limit, steps, tolerance);

    public static GgmlProjectionWorkspace? Create(TransformerShape model, Workload job)
    {
        int uses = Math.Min(job.ContextTokens, job.Frames);
        if (!job.StreamWeights || job.WeightBytes != sizeof(float) || job.Training ||
            job.MatrixRelativeTolerance <= 0 ||
            model.Storage is not { IsGguf: true } storage || !storage.Encodings.Any(code =>
                GgmlTableLayout.Supports((GgmlType)code) && TrialMargin((GgmlType)code, uses) > 0)) return null;
        return new(PipelinePlanner.ConversionBufferBytes, uses, job.MatrixRelativeTolerance);
    }

    internal readonly record struct Stripe(GgmlTableLayout Layout, Memory<byte> Storage)
    {
        internal void Project(ReadOnlySpan<float> input, Span<float> output, CancellationToken ct) =>
            new GgmlTable(Layout, Storage.Span).Project(input, output[..Layout.Rows], ct);
    }

    internal bool WorthProbing(GgmlType type, int rows, int columns, long directTicks)
    {
        // Avoid compiling and running the candidate just to discard it on small jobs.
        // Use the fastest direct projection, excluding I/O and rows outside the stripe.
        double budget = directTicks * TrialMargin(type, _steps);
        bool first = _savings.Count == 0;
        double cold = first ? Stopwatch.Frequency * FirstTrialSeconds : 0;
        if (directTicks <= 0 || first && budget <= cold) return false;
        var layout = new GgmlTableLayout(type, rows, columns).Within(_limit - UsedBytes);
        if (layout.Rows == 0) return false;
        if (!first && _savings.TryGetValue(layout, out long gain)) return gain > 0;
        return budget * layout.Rows / rows > cold;
    }

    // The GGML read benchmark estimates ~20 ms cold JIT and 7–11 direct passes to pack.
    // The AVX2 four-bit path pays extra sign permutations on each pair of bit planes.
    // This forecast only admits a trial. Its measured costs decide actual reuse.
    private static double TrialMargin(GgmlType type, int uses)
    {
        double fraction = GgmlTableLayout.Wide || type == GgmlType.Q2_K ? .6 : 1d / 3;
        return fraction * (uses - WarmCalls) - PackingPasses - 2 * Pairs;
    }

    internal Stripe? Prepare(GgmlType type, ReadOnlySpan<byte> packed, ReadOnlySpan<float> input,
        Span<float> reference, CancellationToken ct)
    {
        var layout = new GgmlTableLayout(type, reference.Length, input.Length).Within(_limit - UsedBytes);
        if (layout.Rows == 0) return null;
        bool measured = _savings.TryGetValue(layout, out long gain);
        if (measured && gain <= 0) return null;

        long start = Stopwatch.GetTimestamp();
        _storage ??= GC.AllocateUninitializedArray<byte>(_limit);
        var buffer = _storage.AsMemory(UsedBytes, checked((int)layout.Bytes));
        var stripe = new Stripe(layout, buffer);
        var table = new GgmlTable(layout, buffer.Span);
        int stride = checked((int)GgmlBlock.For(type).RowBytes(input.Length));
        var source = packed[..checked(layout.Rows * stride)];
        var actual = reference[..layout.Rows];
        table.Pack(source, ct);
        table.Project(input, table.Verification, ct);
        if (!Accurate(table.Verification, actual))
        {
            _savings[layout] = 0;
            return null;
        }
        if (!measured)
        {
            gain = Compare(stripe, source, input, actual, table.Verification, ct);
            _savings.Add(layout, gain);
        }

        // Include allocation, conversion, verification and the paired trials. Ignore saved
        // file reads in the forecast so an already-hot OS cache cannot overstate the win.
        long setup = Stopwatch.GetTimestamp() - start;
        if (!Amortizes(gain, setup, _steps - WarmCalls))
        {
            _savings[layout] = 0;
            return null;
        }
        UsedBytes += buffer.Length;
        return stripe;
    }

    internal static bool Amortizes(long saving, long setup, int remaining) =>
        saving > 0 && remaining > 0 && (double)saving * remaining > setup;

    private bool Accurate(ReadOnlySpan<float> projected, ReadOnlySpan<float> reference)
    {
        double error = 0, magnitude = 0;
        for (int i = 0; i < projected.Length; i++)
        {
            double difference = (double)projected[i] - reference[i];
            error += difference * difference;
            magnitude += (double)reference[i] * reference[i];
        }
        return magnitude > 0 && double.IsFinite(error + magnitude) && error <= _tolerance * _tolerance * magnitude;
    }

    private static long Compare(Stripe stripe, ReadOnlySpan<byte> packed,
        ReadOnlySpan<float> input, Span<float> reference, Span<float> verification, CancellationToken ct)
    {
        Span<long> direct = stackalloc long[Pairs], lookup = stackalloc long[Pairs];
        int wins = 0;
        for (int i = 0; i < Pairs; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                ct.ThrowIfCancellationRequested();
                long start = Stopwatch.GetTimestamp();
                if (i % 2 == j)
                {
                    GgmlVector.Multiply(stripe.Layout.Type, packed, input, reference);
                    direct[i] = Stopwatch.GetTimestamp() - start;
                }
                else
                {
                    stripe.Project(input, verification, ct);
                    lookup[i] = Stopwatch.GetTimestamp() - start;
                }
            }
            if (lookup[i] < direct[i]) wins++;
        }
        direct.Sort();
        lookup.Sort();
        return wins >= Pairs - 1 && lookup[Pairs / 2] < .96 * direct[Pairs / 2]
            ? direct[Pairs / 2] - lookup[Pairs / 2] : 0;
    }
}
