using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

/// <summary>Join successful, opt-in runs to the exact adapter revision that produced them.</summary>
internal sealed partial class SignatureReport
{
    private sealed record Document(string Revision, string Suite, string Runtime, string ManagedRuntime, Row[] Rows);
    private sealed record Row(string Signature, int Sample, string Phase, string Inputs, string Steps, string Outputs,
        string Processor, string Provider, int Device, string Status, string Sha256);

    private readonly Dictionary<string, List<(Document File, Row Case)>> _cases = new(StringComparer.Ordinal);

    internal static SignatureReport Read(string path, Dictionary<string, string> bindings)
    {
        var proof = new SignatureReport();
        var digest = InventoryReview.Digest(bindings);
        var options = new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            MaxDepth = 5
        };
        var suites = new HashSet<string>(StringComparer.Ordinal);
        var noArguments = OperationCatalog.Standard.Enumerate()
            .Where(c => c.Id.Domain == "aten" && c.Schema is { Inputs.Length: 0, Attributes.Length: 0 })
            .Select(c => c.Id.ToString()).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(path, "*.json").Order(StringComparer.Ordinal))
        {
            using var source = File.OpenRead(file);
            if (source.Length > 32 << 20) throw Invalid();
            var doc = JsonSerializer.Deserialize<Document>(source, options);
            if (doc == null || doc.Revision != digest || doc.Suite.Length is < 1 or > 100 ||
                !doc.Suite.All(char.IsAsciiLetterOrDigit) || Path.GetFileNameWithoutExtension(file) != doc.Suite ||
                !suites.Add(doc.Suite) || !Version.TryParse(doc.Runtime, out _) ||
                !Version.TryParse(doc.ManagedRuntime, out _) ||
                doc.Rows.Length is < 1 or > 65536 || doc.Rows.Any(r => r == null))
                throw Invalid();
            foreach (var group in doc.Rows.GroupBy(r => (r.Signature, r.Sample)))
            {
                if (!bindings.TryGetValue(group.Key.Signature, out var kind) || kind.Length == 0 || group.Key.Sample < 1)
                    throw Invalid();
                var cpu = group.First();
                string provider = kind.StartsWith("Scalar_", StringComparison.Ordinal) ? "ManagedScalar" :
                    kind.StartsWith("Text_", StringComparison.Ordinal) ? "ManagedText" :
                    kind.StartsWith("Query_", StringComparison.Ordinal) ? "ManagedQuery" :
                    kind.StartsWith("Collection_", StringComparison.Ordinal) ? "ManagedCollection" :
                    kind.StartsWith("Control_", StringComparison.Ordinal) ? "ManagedControl" :
                    kind.StartsWith("Property_", StringComparison.Ordinal) ? "ManagedProperty" : "CPUExecutionProvider";
                if (provider is "ManagedScalar" or "ManagedQuery" or "ManagedProperty" or "ManagedText" or "ManagedCollection" or "ManagedControl"
                    && (group.Count() != 1 ||
                    cpu.Phase != nameof(RegionPhase.Inference) || cpu.Steps != kind[(kind.IndexOf('_') + 1)..]))
                    throw Invalid();
                // Empty maps and runtime queries can have a genuinely empty argument list.
                bool nullary = cpu.Inputs.Length == 0 && provider is "ManagedQuery" or "ManagedCollection"
                    && noArguments.Contains(cpu.Signature);
                if (cpu.Processor != "Cpu" || cpu.Status != "Reference" || !Enum.GetNames<RegionPhase>().Contains(cpu.Phase)
                    || !(nullary || Safe(cpu.Inputs)) || !Safe(cpu.Outputs) || !Safe(cpu.Steps)) throw Invalid();
                var processors = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in group)
                {
                    if (item.Phase != cpu.Phase || item.Inputs != cpu.Inputs || item.Outputs != cpu.Outputs ||
                        item.Steps != cpu.Steps || !processors.Add(item.Processor) || !Valid(item, provider)) throw Invalid();
                    if (!proof._cases.TryGetValue(item.Signature, out var cases))
                        proof._cases.Add(item.Signature, cases = []);
                    cases.Add((doc, item));
                }
            }
        }
        if (proof._cases.Count == 0) throw Invalid();
        proof.ReadMeasurements(path, digest, suites);
        return proof;

        static InvalidDataException Invalid() =>
            new("Evidence is incomplete, inconsistent or from a different signature catalog.");
        static bool Safe(string value) => value.Length is > 0 and <= 65536 && char.IsAsciiLetter(value[0]) &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or ',' or '[' or ']' or '>');
        static bool Valid(Row row, string provider)
        {
            if (!(row.Processor switch
                {
                    "Cpu" => (row.Provider == provider || provider == "CPUExecutionProvider" &&
                        row.Provider is "ManagedCpu" or "ManagedCpu+ORT") && row.Device == 0 && row.Status == "Reference",
                    "Gpu" => row.Provider == "DmlExecutionProvider" && row.Device >= 0,
                    "Npu" => row.Provider is "OpenVINOExecutionProvider" or "QNNExecutionProvider" or "VitisAIExecutionProvider",
                    _ => false
                })) return false;
            if (row.Processor == "Cpu" || row.Status == "Verified")
                return row.Sha256.Length == 64 && row.Sha256.All(char.IsAsciiHexDigit);
            return row.Sha256.Length == 0 && row.Status != nameof(RegionOutcome.Executed) &&
                Enum.GetNames<RegionOutcome>().Contains(row.Status);
        }
    }

    internal void Write(string directory, StreamWriter summary, Dictionary<string, string> bindings)
    {
        const string filename = "operator-evidence.csv";
        using var output = new StreamWriter(Path.Combine(directory, filename), false, new UTF8Encoding(true));
        WriteRow("Identifiant du contrat", "Adaptateur sous conditions", "Suite", "Cas", "Phase", "Entrées du bloc",
            "Opérations C#", "Sorties du bloc", "Version du moteur", "Processeur ciblé", "Fournisseur", "Index",
            "Contrôle", "SHA-256 des sorties");
        foreach (var (id, kind) in bindings)
        {
            if (!_cases.TryGetValue(id, out var cases))
            {
                WriteRow(id, kind, "", "", "", "", "", "", "", "", "", "", "Non mesuré", "");
                continue;
            }
            foreach (var (doc, row) in cases)
                WriteRow(id, kind, doc.Suite, row.Sample.ToString(), row.Phase, row.Inputs, row.Steps, row.Outputs,
                    VersionOf(doc, row), row.Processor, row.Provider, row.Device.ToString(), row.Status, row.Sha256);
        }

        WriteMeasurements(directory, summary, bindings);
        summary.WriteLine($"Les [mesures par signature]({filename}) couvrent {_cases.Count} contrats sur CPU. " +
            $"Au moins un exemple a donné un résultat conforme sur GPU pour {Count("Gpu")} contrats et sur NPU pour {Count("Npu")} contrats.");
        summary.WriteLine();
        summary.WriteLine("Chaque exemple décrit les types et les dimensions du bloc après conversion. " +
            "Reference indique le passage du cas de test sur CPU. Verified confirme le placement du bloc et son accord avec le CPU. " +
            "Les autres états indiquent un essai sans validation ou une absence de mesure. Un essai ne qualifie pas les autres formes, types ou pilotes.");
        summary.WriteLine();
        Console.WriteLine($"CPU · {_cases.Count} signatures, GPU · {Count("Gpu")}, NPU · {Count("Npu")}");

        int Count(string processor) => _cases.Values.Count(list =>
            list.Any(entry => entry.Case.Processor == processor && entry.Case.Status == "Verified"));
        static string VersionOf(Document doc, Row row) => row.Provider switch
        {
            "ManagedScalar" or "ManagedQuery" or "ManagedProperty" or "ManagedText" or "ManagedCollection" or
                "ManagedControl" or "ManagedCpu" => doc.ManagedRuntime,
            "ManagedCpu+ORT" => $".NET {doc.ManagedRuntime} + ORT {doc.Runtime}",
            _ => doc.Runtime
        };
        void WriteRow(params string[] fields) =>
            output.WriteLine(string.Join(',', fields.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")));
    }
}
