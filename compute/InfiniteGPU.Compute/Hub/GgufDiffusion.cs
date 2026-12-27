using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private sealed record ExpertArchive(PipelineFile[] Files, GgufVolume[] Volumes);
    private const string HighVolumes = "HighNoise/";
    private const string LowVolumes = "LowNoise/";

    private static bool HasPairedVolumes(HubLocation location, PublicRepository manifest) =>
        location.Folder is "" or HighVolumes or LowVolumes &&
        (location.Checkpoint == null || ComponentCheckpoint.Gguf(location.Checkpoint)) &&
        manifest.Files.Any(f => f.Remote.StartsWith(HighVolumes, StringComparison.Ordinal) &&
            ComponentCheckpoint.Gguf(f.Remote)) &&
        manifest.Files.Any(f => f.Remote.StartsWith(LowVolumes, StringComparison.Ordinal) &&
            ComponentCheckpoint.Gguf(f.Remote));

    private async Task<PipelineBundle> InspectPairedVolumesAsync(string repository, HubLocation location,
        PublicRepository manifest, HubReadPolicy policy, CancellationToken ct)
    {
        bool lowFirst = location.Folder == LowVolumes;
        string folder = lowFirst ? LowVolumes : HighVolumes;
        string other = lowFirst ? HighVolumes : LowVolumes;
        var first = GgufFiles(Subdirectory(manifest, folder), location, policy);
        // An explicitly selected precision applies to both experts. Never combine a
        // selected variant with a different default from the other directory.
        var target = first[0].Remote.Replace(folder[..^1], other[..^1], StringComparison.OrdinalIgnoreCase);
        var second = GgufFiles(Subdirectory(manifest, other), location with { Checkpoint = target }, policy);
        if (first.Length + second.Length > policy.MaxFiles) throw GgufHeader.Invalid();
        var a = await ReadAsync(first, folder);
        var b = await ReadAsync(second, other);
        return await InspectGgufDiffusionAsync(repository, manifest, lowFirst ? [b, a] : [a, b], policy, ct);

        async Task<ExpertArchive> ReadAsync(PipelineFile[] files, string path)
        {
            for (int i = 0; i < files.Length; i++)
            {
                string remote = path + files[i].Remote;
                files[i] = files[i] with
                {
                    Remote = remote, Component = new(location.Repository, manifest.Revision, remote)
                };
            }
            return new(files, await ReadVolumesAsync(files, location, manifest.Revision, policy, ct));
        }
    }

    private async Task<PipelineBundle> InspectGgufDiffusionAsync(string repository, PublicRepository manifest,
        ExpertArchive[] experts, HubReadPolicy policy, CancellationToken ct)
    {
        if (manifest.ComponentBase is not { } id || id.Equals(HubLocation.Parse(repository).Repository,
            StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("A quantized denoiser requires an unambiguous declared base model.");
        bool dual = experts.Length == 2;
        var directories = new Dictionary<string, GgufHeader>(StringComparer.Ordinal);
        var files = new List<PipelineFile>();
        for (int i = 0; i < experts.Length; ++i)
        {
            var (weights, volumes) = experts[i];
            var metadata = volumes[0].Header;
            if (metadata.Architecture != DiffusionArchitecture.Wan ||
                metadata.Number("general.quantization_version", 2) != 2 ||
                metadata.Number("general.file_type", -1) != experts[0].Volumes[0].Header.Number("general.file_type", -1))
                throw new NotSupportedException("The selected quantized denoisers are incompatible.");
            _ = GgufArchive.Collect(volumes);
            var component = i == 0 ? WanState.High : WanState.Low;
            for (int part = 0; part < weights.Length; ++part)
            {
                var file = component.Part(weights[part], part, weights.Length);
                files.Add(file);
                directories.Add(file.Name, volumes[part].Header);
            }
        }

        // Resolve exactly one dependency. Use only its trusted module definitions,
        // tokenizer, T5 and VAE. Never substitute its denoiser for the selected GGUF.
        var selected = await ResolveComponentsAsync(repository, manifest,
            [new("video_base", "WanModel", [id])], policy, ct);
        var source = selected.Resolved["video_base"].Source;
        var (definition, bytes) = await AddVideoBaseAsync(id, source, dual, files, policy, ct);
        var bundle = new PipelineBundle(repository, manifest.Revision, manifest.Tag, DiffusionArchitecture.Wan,
            manifest.License, files)
        {
            ComponentPins = selected.Pins
        };
        return await BindNativeDiffusionAsync(bundle, definition, dual, bytes, policy, ct, directories);
    }

    private async Task<(WanDefinition Definition, long Bytes)> AddVideoBaseAsync(string id, PublicRepository source,
        bool dual, List<PipelineFile> files, HubReadPolicy policy, CancellationToken ct)
    {
        var directory = await ReadDefinitionAsync(id, source, dual, policy, ct);
        var companions = source.Files.Where(f => !f.Remote.Contains('/') && IsRepositoryPath(f.Remote) &&
            ComponentCheckpoint.IsState(f.Remote) && (dual || !ComponentWeight().IsMatch(f.Remote)))
            .OrderBy(f => f.Remote, StringComparer.Ordinal).ToArray();
        var shared = new List<PipelineFile>();
        AddTokenizer(source.Files, shared);
        AddCompanions(companions, shared);
        files.AddRange(shared.Select(f => f with
        {
            Component = new(id, source.Revision, f.Remote), ComponentVocabulary = f.Checkpoint == null
        }));
        return directory;
    }
}
