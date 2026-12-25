namespace InfiniteGPU.Compute.Hub;

/// <summary>Components referenced by the server are immutable, public Hub files. URLs in model
/// metadata are deliberately inert. No credential, redirect target or local path is accepted here.</summary>
public sealed record ComponentSource(string Repository, string Revision, string File)
{
    public static bool Valid(string? source) => TryParse(source, out _, false) || TryParse(source, out _, true);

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
            path.IndexOf('/') != 40 || !HubRevision.ValidCommit(path[..40]) || !HubClient.IsRepositoryPath(path[41..]) ||
            (configuration ? path[41..] != "config.json" : !path.EndsWith(".safetensors", StringComparison.Ordinal))) return false;
        result = new(id, path[..40].ToLowerInvariant(), path[41..]);
        return true;
    }

    internal Uri Address => HubLocation.Parse(Repository).Resolve(Revision, File);
}
