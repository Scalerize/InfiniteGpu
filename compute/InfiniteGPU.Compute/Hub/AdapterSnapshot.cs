using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    /// <summary>Bind the caller's choice of base to an adapter at an immutable revision.
    /// No path from the checkpoint is a local filename or selects a remote host.</summary>
    public async Task<CheckpointSnapshot> SnapshotWithAdapterAsync(string model, string revision, string baseModel,
        double scale, long maxBytes, CancellationToken ct, HubReadPolicy? policy = null, LowRankLayout? layout = null,
        InputProcessor? processorKind = null, bool includeGeneration = false)
    {
        policy ??= new();
        var location = HubLocation.Parse(model);
        string[] fields = baseModel.Split('@');
        var basis = HubLocation.Parse(fields[0]);
        if (fields.Length > 2 || basis.Checkpoint != null ||
            fields.Length == 2 && !HubRevision.ValidCommit(fields[1]) ||
            location.Checkpoint != null && location.Checkpoint != (layout?.File ?? "adapter_model.safetensors") ||
            !HubRevision.ValidCommit(revision) || !double.IsFinite(scale) || Math.Abs(scale) > 3.4e38 ||
            maxBytes <= 0 || policy.MaxFiles < 2)
            throw new ArgumentException("Choose a public base, a pinned adapter and a finite weight.");
        layout?.Validate();
        var repository = await ReadRepositoryAsync(location.Repository, revision, policy with { IncludeAlternatives = true }, ct);
        var source = location.Folder.Length == 0 ? repository : Subdirectory(repository, location.Folder);
        var config = source.Files.SingleOrDefault(f => f.Remote == "adapter_config.json");
        var weights = source.Files.SingleOrDefault(f => f.Remote == (layout?.File ?? "adapter_model.safetensors"));
        if (weights == null || config == null && layout == null || config != null && layout != null)
            throw new NotSupportedException("Choose the adapter file and the matching configuration.");
        if (weights.Bytes >= maxBytes) throw new InvalidDataException("This adapter exceeds the model limit.");

        byte[] bytes = [];
        string? commit = null, declared = null;
        if (config != null)
            (bytes, declared, commit) = await ReadPeftAsync(location, source, config, policy, ct);
        if (declared != null && !string.Equals(basis.Repository, declared, StringComparison.OrdinalIgnoreCase) ||
            declared == null && source.BaseModels.Length > 0 && !source.BaseModels.Contains(basis.Repository, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The selected base is incompatible with the adapter.");
        if (commit != null && fields.Length == 2 && !commit.Equals(fields[1], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The adapter requires a different base revision.");

        var address = location.Resolve(source.Revision, weights.Remote);
        byte[] header = await ReadStateHeaderAsync(address, weights.Bytes, policy, bytes.Length, ct);
        const string alias = "adapter-00000.safetensors";
        var tensors = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ParseHeader(tensors, alias, header, weights.Bytes);
        if (tensors.Count == 0) throw new InvalidDataException("Empty adapter.");
        int left = policy.MaxMetadataBytes - header.Length - 8;
        if (layout != null)
        {
            layout = PackedProjections.Infer(layout, tensors.Values.ToArray());
            layout.Validate();
            bytes = await DescribeLayoutAsync(layout, address, weights.Bytes, tensors.Values, left, ct);
            left -= checked((int)tensors.Values.Where(s => s.Name.EndsWith(".alpha", StringComparison.Ordinal)).Sum(s => s.Length));
        }
        left -= bytes.Length;
        if (left <= 0) throw new InvalidDataException("Adapter metadata exceeds the configured budget.");
        var adapter = new SnapshotAdapter(location.Repository, source.Revision, source.License, scale,
            location.Folder + weights.Remote, bytes, new(alias, HubGraph.OriginPath(0), weights.Bytes, header));
        commit ??= fields.Length == 2 ? fields[1] : (await PinComponentAsync(basis.Repository, ct, policy))[^40..];
        var snapshot = await SnapshotAsync(fields[0], commit, maxBytes - weights.Bytes, ct,
            policy with { MaxFiles = policy.MaxFiles - 1, MaxMetadataBytes = left }, includeLibraryIndex: true,
            processorKind: processorKind, includeGeneration: includeGeneration);
        if (snapshot.Shards.Any(s => s.Remote == adapter.Shard.Remote))
            throw new InvalidDataException("Ambiguous adapter and base locations.");
        return snapshot with { Adapters = [adapter] };
    }

    private async Task<(byte[] Bytes, string? Base, string? Commit)> ReadPeftAsync(HubLocation location,
        PublicRepository source, PipelineFile config, HubReadPolicy policy, CancellationToken ct)
    {
        if (config.Bytes > Math.Min(policy.MaxMetadataBytes, 1 << 20))
            throw new InvalidDataException("Adapter configuration is too large.");
        var bytes = await ReadFileAsync(location.Resolve(source.Revision, config.Remote), (int)config.Bytes, ct);
        if (bytes.Length != config.Bytes) throw new InvalidDataException("Incomplete adapter configuration.");
        using var description = JsonDocument.Parse(bytes);
        var root = description.RootElement;
        if (!IsLowRank(root)) throw new NotSupportedException("This adapter needs a different PEFT implementation.");
        string? commit = root.TryGetProperty("revision", out var rev) && rev.ValueKind == JsonValueKind.String &&
            HubRevision.ValidCommit(rev.GetString()) ? rev.GetString() : null;
        return (bytes, AdapterBase(root), commit);
    }

    private static bool IsLowRank(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("peft_type", out var type) &&
        type.ValueKind == JsonValueKind.String && type.GetString() == "LORA";

    private static string? AdapterBase(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("base_model_name_or_path", out var item) &&
        item.ValueKind == JsonValueKind.String && HubRevision.ValidName(item.GetString()) ? item.GetString() : null;
}
