using System.Text;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;

if (args is not [var directory])
{
    Console.Error.WriteLine("Usage: InfiniteGPU.OperatorInventory <output-directory>");
    return 2;
}

var schemas = LibrarySchemas.Standard;
var rows = schemas.EnumerateSignatures().OrderBy(x => x.Domain, StringComparer.Ordinal)
    .ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Since)
    .ThenBy(x => x.Overload, StringComparer.Ordinal).ToArray();
if (!rows.Any(r => r.Domain == "aten") || !rows.Any(r => r.Domain == ""))
    throw new InvalidDataException("Missing operator signatures.");
Directory.CreateDirectory(directory);
using var md = new StreamWriter(Path.Combine(directory, "operations.md"), false, new UTF8Encoding(false));
using var csv = new StreamWriter(Path.Combine(directory, "operations.csv"), false, new UTF8Encoding(true));
md.WriteLine("# InfiniteGPU · Catalogue des opérations");
md.WriteLine();
md.WriteLine($"ONNX {schemas.OnnxVersion} et PyTorch {schemas.TorchVersion}. Le registre contient {rows.Length} signatures.");
md.WriteLine("Chaque ligne regroupe les versions ou surcharges d’un nom. Le fichier [CSV détaillé](operations.csv) fournit une ligne par signature, y compris les entrées, sorties, attributs et types de noyau enregistrés.");
md.WriteLine();
md.WriteLine("Une correspondance de nom est une piste de normalisation. Elle ne garantit ni la prise en charge d’une surcharge ni le placement matériel. Les versions, types, formes et attributs de l’appel doivent être vérifiés. Les colonnes CPU et DirectML indiquent les types denses enregistrés par contrainte dans ORT, sans préjuger de la disponibilité du GPU ou du NPU.");
md.WriteLine();
md.WriteLine("Les modèles Hugging Face utilisent le graphe, la bibliothèque ou le pipeline associé à chaque dépôt. Il n’existe pas de liste unique d’opérateurs propre au Hub.");
md.WriteLine();
var desktop = RuntimeKernels.Desktop;
var extended = RuntimeKernels.CpuExtension;
WriteRow("Domaine", "Opération", "Version", "Surcharge", "Correspondance nominale", "Écriture", "Obsolète",
    "Entrées", "Sorties", "Attributs", "Signature", "CPU " + desktop.RuntimeVersion,
    "DirectML " + desktop.RuntimeVersion, "CPU " + extended.RuntimeVersion);
foreach (var domain in rows.GroupBy(x => x.Domain))
{
    var names = domain.GroupBy(s => s.Name).ToArray();
    var label = domain.Key switch { "" => "ai.onnx", "aten" => "PyTorch ATen", _ => domain.Key };
    string stats = $"{label} · {names.Length} noms · {domain.Count()} signatures";
    Console.WriteLine(stats);
    md.WriteLine("## " + stats);
    md.WriteLine();
    md.WriteLine("| Opération | Versions ou surcharges | Correspondance nominale |");
    md.WriteLine("| --- | --- | --- |");
    foreach (var group in names)
    {
        bool torch = domain.Key == "aten";
        var kind = torch ? OperationNames.Torch(group.Key) : OperationNames.Onnx(domain.Key, group.Key);
        var variants = group.Select(r => torch ? (r.Overload.Length == 0 ? "default" : r.Overload) : $"{r.Since}");
        md.WriteLine($"| `{group.Key}` | {string.Join(", ", variants)} | {kind?.ToString() ?? "—"} |");
        foreach (var row in group)
        {
            WriteRow(label, row.Name, row.Since?.ToString() ?? "", row.Overload, kind?.ToString() ?? "",
                row.WritesState ? "oui" : "non", row.Deprecated ? "oui" : "non",
                Ports(row.Inputs), Ports(row.Outputs), string.Join(", ", row.Attributes.Select(a => a.Name + " " + a.Type)),
                row.Signature ?? "", Types(row, desktop, KernelProviders.Cpu), Types(row, desktop, KernelProviders.DirectMl),
                Types(row, extended, KernelProviders.Cpu));
        }
    }
    md.WriteLine();
}
md.WriteLine("## Opérations et commandes des pipelines natifs");
md.WriteLine();
md.WriteLine("Ces noms correspondent à des étapes ou commandes internes. Plusieurs opérations élémentaires peuvent composer une étape.");
md.WriteLine();
Native<ImageOperation>();
Native<MobileActivation>();
Native<MobileProjection>();
Native<ClassifierActivation>();
Native<CodecOperation>();
Native<DecoderOp>();
Native<Exchange>();
return 0;

void Native<T>() where T : struct, Enum =>
    md.WriteLine($"- **{typeof(T).Name}** · " + string.Join(", ", Enum.GetNames<T>().Select(name => $"`{name}`")));

void WriteRow(params string[] fields) =>
    csv.WriteLine(string.Join(',', fields.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")));

static string Ports(SchemaPort[] ports) => string.Join(", ", ports.Select(p => $"{p.Name} {p.Type} ({p.Option})"));

static string Types(LibrarySchema row, IRuntimeKernels kernels, KernelProviders provider)
{
    if (row.Since is not int version) return "";
    var key = new OperatorKey(row.Domain, row.Name, version);
    var values = new List<string>();
    foreach (string variable in row.Types.Keys.Order(StringComparer.Ordinal))
    {
        var registered = Enum.GetValues<ScalarType>().Where(type =>
            (kernels.Providers(key, variable, type) & provider) != 0).ToArray();
        if (registered.Length != 0) values.Add($"{variable} ({string.Join(", ", registered)})");
    }
    return string.Join(" / ", values);
}
