namespace InfiniteGPU.Compute.Hub;

/// <summary>A Hub ID with an optional relative folder or self-describing checkpoint file.
/// A repository-controlled path is never used as a path on the worker.</summary>
public sealed record HubLocation(string Repository, string Folder, string? Checkpoint)
{
    public static bool Valid(string? name) => TryParse(name, out _);

    internal static HubLocation Parse(string name) => TryParse(name, out var value)
        ? value! : throw new ArgumentException("Expected owner/model with an optional checkpoint folder.");

    private static bool TryParse(string? name, out HubLocation? location)
    {
        location = null;
        if (string.IsNullOrEmpty(name)) return false;
        int first = name.IndexOf('/');
        if (first < 1) return false;
        int after = name.IndexOf('/', first + 1);
        string repo = after < 0 ? name : name[..after];
        if (!HubRevision.ValidName(repo)) return false;
        if (after < 0)
        {
            location = new(repo, "", null);
            return true;
        }

        string path = name[(after + 1)..];
        if (!InfiniteGPU.Contracts.Models.HubReference.Relative(path)) return false;
        int separator = path.LastIndexOf('/');
        location = path.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
            RepositoryFiles.IsProgramFile(path)
            ? new(repo, path[..(separator + 1)], path[(separator + 1)..])
            : new(repo, path + "/", null);
        return true;
    }

    internal Uri Resolve(string commit, string file)
    {
        if (!HubRevision.ValidCommit(commit) || !InfiniteGPU.Contracts.Models.HubReference.Relative(file))
            throw new InvalidDataException("Invalid checkpoint reference.");
        return new($"https://huggingface.co/{Repository}/resolve/{commit}/{Folder}{file}");
    }
}
