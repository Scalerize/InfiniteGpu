using System.Globalization;
using System.Text;

internal sealed partial class SignatureReport
{
    private sealed record Measurement(long Bytes, long Compile, long First, long? Median, long? Allocated, int Repeats)
    {
        internal long Cold => checked(Compile + First);
    }

    private readonly Dictionary<(string Suite, Row Case), Measurement> _timings = [];

    // A timing is only eligible for comparison after the matching result has
    // passed the numerical and placement checks in the same suite.
    private void ReadMeasurements(string directory, string digest, HashSet<string> suites)
    {
        string folder = Path.Combine(directory, "timings");
        if (!Directory.Exists(folder)) return;
        var index = _cases.Values.SelectMany(rows => rows)
            .Where(item => item.Case.Status is "Reference" or "Verified")
            .ToDictionary(item => (item.File.Suite, item.Case.Signature, item.Case.Sample, item.Case.Processor),
                item => item.Case);
        const string header = "Signature\tSample\tPhase\tInputs\tSteps\tOutputs\tProcessor\tProvider\tDevice\t" +
            "TensorBytes\tCompileNs\tFirstNs\tWarmMedianNs\tThreadAllocatedBytes\tRepetitions";
        foreach (var file in Directory.EnumerateFiles(folder, "*.tsv").Order(StringComparer.Ordinal))
        {
            string suite = Path.GetFileNameWithoutExtension(file);
            using var stream = File.OpenRead(file);
            if (!suites.Contains(suite) || stream.Length is 0 or > 64 << 20) throw Invalid();
            using var source = new StreamReader(stream, new UTF8Encoding(false, true));
            if (source.ReadLine() != "Revision\t" + digest || source.ReadLine() != header || source.EndOfStream)
                throw Invalid();
            while (source.ReadLine() is { } line)
            {
                string[] f = line.Split('\t');
                if (f.Length != 15 || !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out int sample) ||
                    !index.TryGetValue((suite, f[0], sample, f[6]), out var row) ||
                    row.Phase != f[2] || row.Inputs != f[3] || row.Steps != f[4] || row.Outputs != f[5] ||
                    row.Provider != f[7] || row.Device.ToString(CultureInfo.InvariantCulture) != f[8])
                    throw Invalid();
                long bytes = Number(f[9]), compile = Number(f[10]), first = Number(f[11]);
                long? median = f[12].Length == 0 ? null : Number(f[12]);
                long? allocated = f[13].Length == 0 ? null : Number(f[13]);
                int n = f[14] switch { "0" => 0, "5" => 5, _ => throw Invalid() };
                if (compile > long.MaxValue - first || (n == 0) != (median == null) ||
                    (n == 0) != (allocated == null) ||
                    !_timings.TryAdd((suite, row), new(bytes, compile, first, median, allocated, n)))
                    throw Invalid();
            }
        }

        static long Number(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
            out var result) ? result : throw Invalid();
        static InvalidDataException Invalid() =>
            new("Timings must be unique, bounded and match a verified signature, case, shape and provider.");
    }

    private void WriteMeasurements(string directory, StreamWriter summary, Dictionary<string, string> bindings)
    {
        if (_timings.Count == 0) return;
        const string filename = "operator-performance.csv";
        using var output = new StreamWriter(Path.Combine(directory, filename), false, new UTF8Encoding(true));
        Csv("Identifiant du contrat", "Adaptateur sous conditions", "Suite", "Cas", "Phase", "Entrées du bloc",
            "Opérations C#", "Sorties du bloc", "Puce", "Fournisseur", "Index", "Octets des tenseurs",
            "Compilation (ns)", "Premier calcul (ns)", "Total à froid (ns)", "Médiane à chaud (ns)",
            "Octets alloués sur le thread", "Répétitions", "Meilleur à froid", "Meilleur à chaud");
        int compared = 0, repeated = 0;
        var groups = _timings.GroupBy(t => (t.Key.Case.Signature, t.Key.Suite, t.Key.Case.Sample))
            .OrderBy(g => g.Key.Signature, StringComparer.Ordinal).ThenBy(g => g.Key.Suite, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Sample);
        foreach (var group in groups)
        {
            if (group.Select(t => t.Value.Bytes).Distinct().Count() != 1)
                throw new InvalidDataException("A placement comparison requires equal tensor sizes.");
            long? cold = group.Count() > 1 ? group.Min(t => t.Value.Cold) : null;
            long? warm = group.Count(t => t.Value.Median.HasValue) > 1 ? group.Min(t => t.Value.Median) : null;
            if (cold.HasValue) ++compared;
            if (warm.HasValue) ++repeated;
            foreach (var ((suite, row), measurement) in group.OrderBy(t => t.Key.Case.Processor, StringComparer.Ordinal))
                Csv(row.Signature, bindings[row.Signature], suite, row.Sample, row.Phase, row.Inputs, row.Steps,
                    row.Outputs, row.Processor, row.Provider, row.Device, measurement.Bytes, measurement.Compile,
                    measurement.First, measurement.Cold, measurement.Median, measurement.Allocated, measurement.Repeats,
                    Best(measurement.Cold, cold), Best(measurement.Median, warm));
        }
        summary.WriteLine($"Les [durées par forme]({filename}) contiennent {_timings.Count} mesures. " +
            $"{compared} cas permettent de comparer plusieurs puces à froid et {repeated} à chaud. " +
            "À froid, le total inclut compilation et premier calcul. À chaud, la médiane porte sur cinq calculs vérifiés. " +
            "Le classement reste vide quand aucune comparaison n’est possible et ne détermine pas le placement sur un autre appareil.");
        summary.WriteLine();
        Console.WriteLine($"Durées · {_timings.Count} mesures, {compared} comparaisons à froid, {repeated} à chaud");

        static string Best(long? value, long? minimum) => value == null || minimum == null
            ? "" : value == minimum ? "Oui" : "Non";
        void Csv(params object?[] fields) =>
            output.WriteLine(string.Join(',', fields.Select(value => "\"" +
                (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Replace("\"", "\"\"") + "\"")));
    }
}
