using System.Text;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Formats.Onnx;

if (args is not ([_] or [_, "--batch", _] or [_, "--batch", _, "--retry", _] or [_, "--compare" or "--evidence", _] or [_, "--compare", _, "--evidence", _]))
{
    Console.Error.WriteLine("Usage: InfiniteGPU.OperatorInventory <output-directory> [--compare <previous-operations.csv>] [--evidence <tests-directory>]");
    Console.Error.WriteLine("       InfiniteGPU.OperatorInventory <output-directory> --batch <results-directory> [--retry <previous-failures.txt>]");
    return 2;
}
var directory = args[0];

var schemas = LibrarySchemas.Standard;
var contracts = OperationCatalog.Standard.Enumerate().ToArray();
var standard = contracts.Where(c => !c.IsExtension).ToDictionary(c => c.Schema!);
var rows = schemas.EnumerateSignatures().OrderBy(x => x.Domain, StringComparer.Ordinal)
    .ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Since)
    .ThenBy(x => x.Overload, StringComparer.Ordinal).ToArray();
if (contracts.Select(c => c.Id).Distinct().Count() != contracts.Length ||
    standard.Count != rows.Length || rows.Any(row => !standard.ContainsKey(row)) ||
    rows.Count(r => r.Domain == "aten") != 3835 || rows.Count(r => r.Since.HasValue) != 635)
    throw new InvalidDataException("Unexpected inventory. Review the pinned schemas before updating coverage.");
var adapters = rows.ToDictionary(row => row, Adapter);
var bindings = rows.ToDictionary(row => standard[row].Id.ToString(),
    row => adapters[row] ?? "", StringComparer.Ordinal);
if (args is [_, "--batch", ..])
    return SignatureBatch.Summarize(bindings, args[2], directory, args.Length == 5 ? args[4] : null);
if (args is [_, "--compare", ..] && !InventoryReview.Compare(args[2], directory, bindings)) return 2;
SignatureReport? report;
try { report = args is [.., "--evidence", _] ? SignatureReport.Read(args[^1], bindings) : null; }
catch (Exception error) when (error is InvalidDataException or IOException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine("Unable to validate the selected signature measurements.");
    return 2;
}
InventoryReview.Summarize(bindings);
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
var adapted = adapters.Values.Count(kind => kind != null);
md.WriteLine($"Chaque signature a son propre contrat. {adapted} signatures ont un adaptateur vers les primitives communes pour au moins une configuration. Les {rows.Length - adapted} autres restent à traiter par leur moteur d’origine ou à refuser si aucun moteur compatible n’est disponible. Ces chiffres ne mesurent pas la couverture matérielle.");
md.WriteLine();
report?.Write(directory, md, bindings);
md.WriteLine("Le [bilan des familles restantes](remaining.md) détaille les contrats sans conversion commune et les priorités de vérification.");
md.WriteLine();
md.WriteLine($"## Moteur C# · {Enum.GetValues<OperationKind>().Length} opérations tensorielles et {Enum.GetValues<ScalarFunction>().Length} fonctions scalaires");
md.WriteLine();
md.WriteLine("Ces opérations constituent le vocabulaire du moteur. La forme d’un appel, ses types et ses attributs déterminent si chaque adaptateur peut le convertir.");
md.WriteLine();
Native<OperationKind>();
md.WriteLine();
md.WriteLine("Les fonctions scalaires du graphe s’exécutent en C# sur le CPU pour déterminer un attribut ou une décision de contrôle. Les mesures ManagedScalar portent uniquement sur ces expressions sans tenseur.");
Native<ScalarFunction>();
md.WriteLine();
md.WriteLine("Les expressions de texte du modèle utilisent le CPU et des attributs ASCII bornés. Elles produisent des paramètres pour le graphe. Les mesures ManagedText ne qualifient aucun accélérateur.");
md.WriteLine();
md.WriteLine("ManagedQuery vérifie les décisions du graphe en C# sur les types, les appareils et les valeurs scalaires. La variante hash.generic est limitée à None. Pour device.with_index, la référence assemble le nom et l’indice avec torch.device puis vérifie la même adresse avec aten.device.default.");
Native<TextFunction>();
md.WriteLine();
md.WriteLine("Les expressions de liste ou de dictionnaire sont évaluées en C# sur les valeurs primitives du graphe. Les mutations exigent une collection privée créée dans le graphe en cours. Les preuves ManagedCollection comprennent la valeur et l’état final de la collection.");
Native<CollectionFunction>();
md.WriteLine();
md.WriteLine($"## Exécution dynamique PyTorch · {Enum.GetValues<FxOp>().Length} codes FX");
md.WriteLine();
md.WriteLine("Le pont FX transporte les tenseurs denses FP32 et booléens ainsi que les indices entiers 64 bits. Un code FX peut correspondre à une variante ou à une décomposition en plusieurs opérations communes.");
md.WriteLine();
Native<FxOp>();
md.WriteLine();
var desktop = RuntimeKernels.Desktop;
var extended = RuntimeKernels.CpuExtension;
var remaining = new List<PendingSignature>(rows.Length - adapted);
WriteRow("Domaine", "Opération", "Version", "Surcharge", "Correspondance nominale", "Écriture", "Obsolète",
    "Entrées", "Sorties", "Attributs", "Signature", "CPU " + desktop.RuntimeVersion,
    "DirectML " + desktop.RuntimeVersion, "CPU " + extended.RuntimeVersion,
    "Identifiant du contrat", "Adaptateur sous conditions", "Alias", "Effets conservés", "Partition");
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
            var contract = standard[row];
            var adapter = adapters[row];
            var cpu = Types(row, desktop, KernelProviders.Cpu);
            var directMl = Types(row, desktop, KernelProviders.DirectMl);
            var extension = Types(row, extended, KernelProviders.Cpu);
            if (adapter == null) remaining.Add(new(contract, cpu, directMl, extension));
            WriteRow(label, row.Name, row.Since?.ToString() ?? "", row.Overload, kind?.ToString() ?? "",
                row.WritesState ? "oui" : "non", row.Deprecated ? "oui" : "non",
                Ports(row.Inputs), Ports(row.Outputs), string.Join(", ", row.Attributes.Select(a => a.Name + " " + a.Type)),
                row.Signature ?? "", cpu, directMl, extension, contract.Id.ToString(), adapter ?? "",
                contract.HasAliases ? "oui" : "non", contract.Effects.ToString(), contract.Partition.ToString());
        }
    }
    md.WriteLine();
}
if (remaining.Count != rows.Length - adapted) throw new InvalidDataException("Incomplete remaining inventory.");
PendingSignature.Write(directory, remaining, desktop.RuntimeVersion, extended.RuntimeVersion);
md.WriteLine("## Extensions des plateformes");
md.WriteLine();
foreach (var entry in contracts.Where(c => c.IsExtension).OrderBy(c => c.Id.ToString(), StringComparer.Ordinal))
    md.WriteLine($"- `{entry.Id}` · {entry.Partition}");
md.WriteLine();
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

static string? Adapter(LibrarySchema row) =>
    row.Domain == "aten" ? AtenOperations.AdapterName(row) : OnnxOperations.AdapterName(row);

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
