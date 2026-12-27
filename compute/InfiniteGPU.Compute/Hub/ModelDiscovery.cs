using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public enum ModelLoadFailure
{
    AccessRequired, GraphAvailable, NeedsBase, SelectVariant, ProgramRequired, CaptureAvailable, Incomplete
}

/// <summary>Each candidate is a public Hub selector with an optional relative folder.
/// The role and the implementation library come from a trusted component contract.</summary>
public sealed record ComponentRequirement(string Role, string Library, string[] Candidates, bool Optional = false)
{
    public bool AllowCompatibleSource { get; init; }
}

/// <summary>Safe alternatives from the same public manifest as the failed inspection.
/// They are hints for another validated inspection, never authorization to run a graph.</summary>
public sealed record ModelAlternatives(string Repository, string Revision, string[] Graphs, string[] Variants,
    string[] BaseModels, bool CanCapture)
{
    public ComponentRequirement[]? Components { get; init; }
    public IReadOnlyDictionary<string, string>? ComponentPins { get; init; }
    public bool CanCombine { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanTokenize { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanProcessMedia { get; init; }
    public string[]? AdapterFiles { get; init; }
    public LibraryComponent[]? LibraryComponents { get; init; }
    public string[]? LibraryTasks { get; init; }
    public string[]? ProgramFiles { get; init; }
}

public sealed class ModelLoadException(ModelLoadFailure failure, string message, ModelAlternatives? alternatives,
    Exception? inner = null) : NotSupportedException(message, inner)
{
    public ModelLoadFailure Failure { get; } = failure;
    public ModelAlternatives? Alternatives { get; } = alternatives;
}

public sealed partial class HubClient
{
    private static bool IsAdapterTag(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is "lora" or "adapter" or "peft";

    private static string[] ReadBases(JsonElement card)
    {
        if (card.ValueKind != JsonValueKind.Object || !card.TryGetProperty("base_model", out var bases)) return [];
        if (bases.ValueKind == JsonValueKind.String && HubRevision.ValidName(bases.GetString()))
            return [bases.GetString()!];
        if (bases.ValueKind != JsonValueKind.Array) return [];
        return bases.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.String)
            .Select(b => b.GetString()!).Where(HubRevision.ValidName).Distinct(StringComparer.Ordinal).Take(8).ToArray();
    }

    private static string? DeclaredLibrary(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object) return null;
        static bool Declared(JsonElement value) =>
            value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());

        if (config.TryGetProperty("model_type", out var type))
            return Declared(type) ? "transformers" : null;
        return config.TryGetProperty("_class_name", out var cls) && Declared(cls) ? "diffusers" : null;
    }

    // The selector accepts at most 32 entries and 640 characters per complete path.
    private const int AlternativeLimit = 32;
    private const int AlternativePathLimit = 640;

    private static IEnumerable<string> PipelineFolders(HashSet<string> weightFolders, HashSet<string> descriptions)
    {
        // A pipeline stores its weights in role subfolders. Match both files of a role
        // in that exact directory, without fetching an index before the user selects it.
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (string role in weightFolders)
        {
            int slash = role.LastIndexOf('/');
            if (slash < 1 || !LibraryIndex.SafeName(role[(slash + 1)..]) ||
                !descriptions.Contains(role + "/config.json")) continue;
            string parent = role[..slash];
            if (descriptions.Contains(parent + "/" + LibraryIndex.Standard) ||
                descriptions.Contains(parent + "/" + LibraryIndex.Modular))
                candidates.Add(parent);
        }
        return candidates.OrderBy(path => path.Count(c => c == '/')).ThenBy(path => path, StringComparer.Ordinal);
    }

    private async Task<ModelLoadException> DescribeFailureAsync(HubLocation location, PublicRepository manifest,
        HubReadPolicy policy, Exception error, bool? hasLibrary, CancellationToken ct)
    {
        // A graph filename is relative to the repository, a variant is a complete
        // Hub selector. Never expose an arbitrary URL or a path from model code.
        var graphs = new SortedSet<string>(StringComparer.Ordinal);
        var variants = new SortedSet<string>(StringComparer.Ordinal);
        var weightFolders = new HashSet<string>(StringComparer.Ordinal);
        var descriptions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in manifest.Files)
        {
            string path = item.Remote;
            int slash = path.LastIndexOf('/');
            if (slash < 1 || path.Length > 384 || !IsRepositoryPath(path)) continue;
            if (CaptureWeight(path)) weightFolders.Add(path[..slash]);
            else if (path[(slash + 1)..] is "config.json" or LibraryIndex.Standard or LibraryIndex.Modular)
                descriptions.Add(path);
        }

        void OfferVariant(string relative, bool folder = false)
        {
            string selector = $"{location.Repository}/{location.Folder}{relative}";
            if (selector.Length <= AlternativePathLimit && (!folder || HubLocation.Parse(selector).Checkpoint == null))
                variants.Add(selector);
        }

        // Reserve room for complete pipelines before their many individual components
        // can exhaust the menu, irrespective of the order of the Hub directory.
        if (location.Checkpoint == null)
            foreach (string folder in PipelineFolders(weightFolders, descriptions))
            {
                if (variants.Count >= AlternativeLimit) break;
                OfferVariant(folder, folder: true);
            }
        bool hasDescription = false, hasTensor = false, adapter = manifest.IsAdapter;
        foreach (var item in manifest.Files)
        {
            string file = item.Remote;
            if (file.Length > 384 || !IsRepositoryPath(file)) continue;
            if (file is "model_index.json" or "modular_model_index.json" or "config.json") hasDescription = true;
            if (file is "adapter_config.json" or "adapter_model.safetensors" or "adapter_model.bin")
                adapter = true;
            if (!file.Contains('/') && CaptureWeight(file)) hasTensor = true;
            if (graphs.Count < AlternativeLimit && location.Folder.Length + file.Length <= AlternativePathLimit &&
                IsGraphPath(file)) graphs.Add(location.Folder + file);
            if (variants.Count >= AlternativeLimit || location.Checkpoint != null) continue;
            if (GgufWeight(file) && IsProgramFile(file) || file.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase))
                OfferVariant(file);
            else if (file.EndsWith("/config.json", StringComparison.Ordinal) ||
                     file.EndsWith("/model_index.json", StringComparison.Ordinal))
            {
                string folder = file[..file.LastIndexOf('/')];
                if (weightFolders.Contains(folder)) OfferVariant(folder, folder: true);
            }
        }
        var programFiles = !adapter ? manifest.Files.Select(f => f.Remote)
            .Where(file => IsProgramFile(file) && (location.Checkpoint == null || file == location.Checkpoint))
            .OrderBy(f => f.Count(c => c == '/')).ThenBy(f => f, StringComparer.Ordinal).Take(32).ToArray() : [];
        void OfferCheckpoints(IEnumerable<string> files)
        {
            foreach (var file in files)
            {
                if (variants.Count >= AlternativeLimit) break;
                OfferVariant(file);
            }
        }
        if (location.Checkpoint == null && programFiles.Count(f => !f.Contains('/')) > 1)
            OfferCheckpoints(programFiles.TakeWhile(f => !f.Contains('/')));
        bool canCapture = !adapter && hasTensor && (location.Checkpoint == null
            ? CaptureSource(manifest) != null : programFiles.Contains(location.Checkpoint));
        if (canCapture && hasLibrary == null &&
            manifest.Files.SingleOrDefault(f => f.Remote == "config.json") is { Bytes: > 0 and <= 4194304 } metadata)
        {
            // A selected file may have bypassed the ordinary checkpoint reader.
            // Inspect its configuration only when offering a conversion.
            try
            {
                var bytes = await ReadDescriptionAsync(location.Resolve(manifest.Revision, metadata.Remote), metadata, policy, ct);
                using var document = JsonDocument.Parse(bytes);
                hasLibrary = DeclaredLibrary(document.RootElement) != null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or HttpRequestException)
            {
                hasLibrary = false;
            }
        }
        canCapture &= hasLibrary == true;
        bool combine = false;
        var bases = manifest.BaseModels;
        if (adapter && location.Checkpoint is null or "adapter_model.safetensors" &&
            manifest.Files.Any(f => f.Remote == "adapter_model.safetensors") &&
            manifest.Files.FirstOrDefault(f => f.Remote == "adapter_config.json") is { } config &&
            config.Bytes is > 0 and <= 1048576 && config.Bytes <= policy.MaxMetadataBytes)
        {
            try
            {
                var bytes = await ReadFileAsync(location.Resolve(manifest.Revision, config.Remote), (int)config.Bytes, ct);
                using var settings = JsonDocument.Parse(bytes);
                var root = settings.RootElement;
                if (AdapterBase(root) is { } name) bases = [name];
                combine = IsLowRank(root);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or HttpRequestException)
            {
                // A missing hint cannot authorize composition. Other exports remain usable.
            }
        }
        string[]? adapterFiles = null;
        if (!manifest.Files.Any(f => f.Remote == "adapter_config.json"))
        {
            // A repository can mix full checkpoints and standalone adapters without tagging either.
            // These are candidates for an explicit choice. Only a verified pair of factors can be used.
            var foldersWithConfig = manifest.Files.Select(f => f.Remote)
                .Where(f => f.EndsWith("/adapter_config.json", StringComparison.Ordinal))
                .Select(f => f[..(f.LastIndexOf('/') + 1)]).ToHashSet(StringComparer.Ordinal);
            var candidates = adapter ? manifest.Files.Select(f => f.Remote).Where(IsProgramFile) : programFiles;
            var files = candidates.Where(f => (location.Checkpoint == null || f == location.Checkpoint) &&
                    f.EndsWith(".safetensors", StringComparison.Ordinal) &&
                    !foldersWithConfig.Contains(f[..(f.LastIndexOf('/') + 1)]))
                .Order(StringComparer.Ordinal).Take(32).ToArray();
            if (files.Length > 0) adapterFiles = files;
            // A collection can publish standalone states and low-rank pairs
            // under the same tag, including in subfolders. Offer the files
            // without guessing their role or probing every variant.
            if (location.Checkpoint == null && (adapter || !hasDescription) &&
                (files.Length > 1 || foldersWithConfig.Count > 0))
                OfferCheckpoints(files);
        }
        combine |= adapterFiles != null;
        LibraryComponent[]? modules = null;
        string[]? libraryTasks = null;
        if (!adapter && location.Checkpoint == null && weightFolders.Count > 0)
        {
            try
            {
                var index = await ReadLibraryIndexAsync(location, manifest, policy, ct);
                var candidates = index?.Components.Where(c => weightFolders.Contains(c.Name) &&
                    manifest.Files.Any(f => f.Remote == c.Name + "/config.json") &&
                    manifest.Files.Any(f => f.Remote.StartsWith(c.Name + "/", StringComparison.Ordinal) &&
                        CaptureWeight(f.Remote))).Take(32).ToArray();
                if (candidates is { Length: > 0 }) modules = candidates;
                if (index != null && modules is { Length: >= 2 })
                    libraryTasks = index.Tasks(manifest.Tag, manifest.Files);
            }
            catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidDataException or HttpRequestException)
            {
                // Other independent formats can still be selected.
            }
        }
        var choices = new ModelAlternatives(location.Repository, manifest.Revision, [.. graphs],
            [.. variants], bases, canCapture)
        {
            CanCombine = combine, AdapterFiles = adapterFiles, LibraryComponents = modules,
            CanTokenize = canCapture && manifest.Files.Any(f => ProcessorSnapshot.Required(f.Remote, InputProcessor.Text)),
            CanProcessMedia = canCapture && manifest.Files.Any(f => ProcessorSnapshot.Required(f.Remote, InputProcessor.Media)),
            LibraryTasks = libraryTasks,
            ProgramFiles = programFiles.Length > 0 ? programFiles : null
        };
        var (reason, message) = choices switch
        {
            { Graphs.Length: > 0 } => (ModelLoadFailure.GraphAvailable, TensorProgram.Graph),
            _ when adapter => (ModelLoadFailure.NeedsBase,
                combine ? "This adapter needs a compatible base model." :
                    "This is an adapter. Use its compatible base and export the combined model."),
            { CanCapture: true } => (ModelLoadFailure.CaptureAvailable, error.Message switch
            {
                TensorProgram.UnsupportedActivation => TensorProgram.UnsupportedActivation,
                TensorProgram.MissingTokenizer => "The text vocabulary is missing. Import the original graph with numeric inputs or choose a model with its tokenizer.",
                _ => "This model needs its original architecture. Try importing its PyTorch graph."
            }),
            { Variants.Length: > 0 } when !manifest.Files.Any(static f => f.Remote == "model_index.json") =>
                (ModelLoadFailure.SelectVariant, "Choose a checkpoint or a model folder to inspect its inputs."),
            _ when !hasDescription || hasLibrary == false && programFiles.Length > 0 => (ModelLoadFailure.ProgramRequired,
                "The weights alone do not describe the calculation. Import the model with its architecture."),
            _ => (ModelLoadFailure.Incomplete, error is NotSupportedException ? error.Message : TensorProgram.Incomplete)
        };
        return new(reason, message, choices, error);
    }
}
