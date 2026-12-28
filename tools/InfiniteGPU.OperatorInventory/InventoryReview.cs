using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualBasic.FileIO;

/// <summary>Review the exact mappings checked by InventoryRegressionTests.
/// A comparison never changes the reviewed digest or the previous reports.</summary>
internal static class InventoryReview
{
    internal static void Summarize(Dictionary<string, string> current)
    {
        int mapped = current.Values.Count(v => v.Length != 0);
        int aten = current.Count(p => p.Key.StartsWith("aten::", StringComparison.Ordinal) && p.Value.Length != 0);
        Console.WriteLine($"{mapped} / {current.Count} · {aten} ATen · {mapped - aten} ONNX · {current.Count - mapped} sans adaptateur");
        Console.WriteLine($"Empreinte actuelle · {Digest(current)}");
    }

    internal static bool Compare(string path, string destination, Dictionary<string, string> current)
    {
        var baseline = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            // Refuse to replace any part of the baseline. Use a fresh destination
            // even when a path resolves through a directory link.
            if (File.Exists(Path.Combine(destination, "operations.csv")))
                throw new InvalidDataException();
            using var csv = new TextFieldParser(path, Encoding.UTF8, true)
            {
                HasFieldsEnclosedInQuotes = true,
                TrimWhiteSpace = false
            };
            csv.SetDelimiters(",");
            var header = csv.ReadFields() ?? throw new InvalidDataException();
            int id = Column(header, "Identifiant du contrat");
            int name = Column(header, "Adaptateur sous conditions");
            while (csv.ReadFields() is { } fields)
            {
                if (fields.Length != header.Length || !current.ContainsKey(fields[id]) ||
                    !baseline.TryAdd(fields[id], fields[name]) || fields[name].Length > 128 ||
                    !fields[name].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                    throw new InvalidDataException();
            }
            if (baseline.Count != current.Count) throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   InvalidDataException or MalformedLineException or ArgumentException)
        {
            Console.Error.WriteLine("Comparison requires a readable CSV with the exact source contract IDs and a fresh destination.");
            return false;
        }
        Console.WriteLine($"Empreinte précédente · {Digest(baseline)}");
        int changes = 0;
        foreach (var (id, name) in current.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string prior = baseline[id];
            if (prior == name) continue;
            Console.WriteLine($"{id} · {Describe(prior)} → {Describe(name)}");
            changes++;
        }
        Console.WriteLine($"Correspondances modifiées · {changes}");
        return true;

        static int Column(string[] fields, string expected)
        {
            int index = Array.IndexOf(fields, expected);
            if (index < 0 || index != Array.LastIndexOf(fields, expected)) throw new InvalidDataException();
            return index;
        }
        static string Describe(string name) => name.Length == 0 ? "∅" : name;
    }

    internal static string Digest(Dictionary<string, string> bindings)
    {
        var lines = bindings.Select(p => $"{p.Key}={p.Value}").Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }
}
