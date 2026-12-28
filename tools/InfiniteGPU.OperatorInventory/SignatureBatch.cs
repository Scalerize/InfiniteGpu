using System.Text;

/// <summary>Merge only completed cases of one adapter revision. An unsupported signature can
/// never count as a numerical pass. Missing results are retried, including interrupted suites.</summary>
internal static class SignatureBatch
{
    internal static int Summarize(Dictionary<string, string> bindings, string input, string output, string? retry)
    {
        try
        {
            string revision = InventoryReview.Digest(bindings);
            var expected = new HashSet<string>(StringComparer.Ordinal);
            if (retry == null)
            {
                foreach (var (id, mapping) in bindings)
                    if (mapping.Length != 0) expected.Add(id);
            }
            else
            {
                foreach (string id in File.ReadLines(retry))
                    if (!bindings.TryGetValue(id, out string? mapping) || mapping.Length == 0 || !expected.Add(id))
                        throw new InvalidDataException("Retry file contains an unknown, unmapped, or repeated ID.");
            }
            if (expected.Count == 0) throw new InvalidDataException("No signature to validate.");

            var actual = new Dictionary<string, (string Suite, string Status)>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(input, "*.tsv").Order(StringComparer.Ordinal))
            {
                string suite = Path.GetFileNameWithoutExtension(file);
                using var reader = File.OpenText(file);
                if (suite.Length is < 1 or > 100 || !suite.All(char.IsAsciiLetterOrDigit) ||
                    reader.ReadLine() != "Revision\t" + revision || reader.ReadLine() != "Signature\tStatus")
                    throw new InvalidDataException("Unexpected file or incompatible adapter revision.");
                while (reader.ReadLine() is { } line)
                {
                    if (line.Split('\t') is not [var id, var status] || status is not ("Passed" or "Failed") ||
                        !expected.Contains(id) || !actual.TryAdd(id, (suite, status)))
                        throw new InvalidDataException($"Invalid or duplicate case in {suite}.");
                }
            }

            Directory.CreateDirectory(output);
            int passed = 0, failed = 0, missing = 0;
            using var report = Create("signatures.tsv");
            using var rerun = Create("retry.txt");
            report.WriteLine("Signature\tAdapter\tSuite\tStatus");
            foreach (var (id, mapping) in bindings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (retry != null && !expected.Contains(id)) continue;
                if (mapping.Length == 0)
                {
                    report.WriteLine($"{id}\t\t\tUnmapped");
                    continue;
                }
                if (!actual.TryGetValue(id, out var item))
                {
                    item = ("", "Missing");
                    ++missing;
                }
                else if (item.Status == "Passed") ++passed;
                else ++failed;
                report.WriteLine($"{id}\t{mapping}\t{item.Suite}\t{item.Status}");
                if (item.Status != "Passed") rerun.WriteLine(id);
            }
            Console.WriteLine($"{passed} passed, {failed} failed, {missing} missing out of {expected.Count} selected. " +
                $"{bindings.Values.Count(s => s.Length == 0)} catalog entries have no common mapping.");
            return passed == expected.Count ? 0 : 1;

            StreamWriter Create(string name) => new(new FileStream(Path.Combine(output, name),
                FileMode.CreateNew, FileAccess.Write, FileShare.None), new UTF8Encoding(false));
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }
}
