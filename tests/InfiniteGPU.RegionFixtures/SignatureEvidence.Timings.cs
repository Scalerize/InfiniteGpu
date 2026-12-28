using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    private sealed record TimedRow(Row Row, RegionTimings Timing);
    private readonly List<TimedRow>? _timings;

    // Separate files preserve the deterministic evidence digest across hardware and runs.
    private void WriteTimings(string suite)
    {
        if (_timings is not { Count: > 0 } || _directory == null) return;
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "timings"));
        string path = Path.Combine(folder.FullName, suite + ".tsv");
        using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None),
            new UTF8Encoding(false));
        output.WriteLine("Revision\t" + Revision.Value);
        output.WriteLine("Signature\tSample\tPhase\tInputs\tSteps\tOutputs\tProcessor\tProvider\tDevice\tTensorBytes\tCompileNs\tFirstNs\tWarmMedianNs\tThreadAllocatedBytes\tRepetitions");
        foreach (var (row, t) in _timings)
        {
            string median = t.Samples > 0 ? Duration(t.WarmTicks) : "";
            string allocations = t.Samples > 0 ? t.ThreadBytes.ToString(CultureInfo.InvariantCulture) : "";
            output.WriteLine(FormattableString.Invariant(
                $"{row.Signature}\t{row.Sample}\t{row.Phase}\t{row.Inputs}\t{row.Steps}\t{row.Outputs}\t{row.Processor}\t{row.Provider}\t{row.Device}\t{t.TensorBytes}\t{Duration(t.CompileTicks)}\t{Duration(t.FirstTicks)}\t{median}\t{allocations}\t{t.Samples}"));
        }

        static string Duration(long ticks) =>
            (ticks * (1_000_000_000d / Stopwatch.Frequency)).ToString("F0", CultureInfo.InvariantCulture);
    }
}
