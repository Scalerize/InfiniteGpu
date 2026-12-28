namespace InfiniteGPU.Compute.Hub;

/// <summary>Components referenced by the server are immutable, public Hub files. URLs in model
/// metadata are deliberately inert. No credential, redirect target or local path is accepted here.</summary>
public sealed record ComponentSource(string Repository, string Revision, string File)
{
    internal static ComponentSource? Weight(string? reference) =>
        TryParse(reference, out var value, false) ? value : null;

    public static bool Valid(string? source) => TryParse(source, out _, false) || TryParse(source, out _, true) ||
        TryRepository(source, out _, out _);

    internal static string? BaseRevision(HubReadPolicy policy, string repository, string? selector = null)
    {
        if (policy.PinnedComponents != null && policy.PinnedComponents.TryGetValue(selector ?? repository, out var reference))
        {
            // Only the catalog may resolve a named candidate. A lease always needs the resulting immutable pin.
            if (reference == "" && policy.IncludeAlternatives && policy.AutoResolveComponents &&
                policy.CheckpointHeaders == null) return null;
            if (!TryRepository(reference, out var id, out var revision) || id != repository)
                throw new InvalidDataException("A dependency pin does not match the declared base repository.");
            return revision;
        }
        if (policy.CheckpointHeaders != null)
            throw new InvalidDataException("The assigned provider must receive the immutable base revision.");
        return null;
    }

    private static bool TryRepository(string? value, out string? repository, out string? revision)
    {
        repository = revision = null;
        if (value?.Split('@') is not [var id, var commit] || !HubRevision.ValidName(id) ||
            !HubRevision.ValidCommit(commit)) return false;
        repository = id;
        revision = commit.ToLowerInvariant();
        return true;
    }

    internal static ComponentSource For(HubReadPolicy policy, string key) =>
        policy.PinnedComponents != null && policy.PinnedComponents.TryGetValue(key, out string? reference) &&
        TryParse(reference, out var source, false) ? source! :
            throw new NotSupportedException("A pretrained component of this model is not configured on the server.");

    internal static ComponentSource ForConfiguration(HubReadPolicy policy, string repository) =>
        policy.PinnedComponents != null && policy.PinnedComponents.TryGetValue(repository, out string? reference) &&
        TryParse(reference, out var source, true) && source!.Repository == repository ? source :
            throw new NotSupportedException("The image encoder configuration is not pinned on the server.");

    private static bool TryParse(string? value, out ComponentSource? result, bool configuration)
    {
        result = null;
        if (value == null || value.Split('@') is not [var id, var path] || !HubRevision.ValidName(id) ||
            path.IndexOf('/') != 40 || !HubRevision.ValidCommit(path[..40]) || !InfiniteGPU.Contracts.Models.HubReference.Relative(path[41..]) ||
            (configuration ? path[41..] != "config.json" : !path.EndsWith(".safetensors", StringComparison.Ordinal))) return false;
        result = new(id, path[..40].ToLowerInvariant(), path[41..]);
        return true;
    }

    internal Uri Address => HubLocation.Parse(Repository).Resolve(Revision, File);
}
