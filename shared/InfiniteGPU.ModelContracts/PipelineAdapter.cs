using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Contracts.Models;

/// <summary>An explicit low-rank checkpoint and an immutable base library.
/// Coefficients and paths are part of the assignment, never inferred from a title.</summary>
public sealed record PipelineAdapter(
    string Basis,
    string File,
    string Scaling,
    [property: JsonRequired] double Scale,
    double? Alpha = null,
    int Version = 1)
{
    /// <summary>Version 2 selects a single file inside Basis. The repository,
    /// optional folder and immutable revision remain in Basis.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BasisFile { get; init; }

    public bool IsValid() => Valid(allowUnpinned: false);

    /// <summary>Only the initial inspection may resolve an explicit public base to an immutable commit.</summary>
    public bool CanInspect() => Valid(allowUnpinned: true);

    /// <summary>Retain the component folder while binding the revision of its own repository.</summary>
    public PipelineAdapter? AtRevision(string? source)
    {
        if (source is not { Length: > 43 and <= 234 } || source[^41] != '@' ||
            !HubReference.Commit(source[^40..]) || !CanInspect() || IsValid()) return null;
        string revision = source[^40..].ToLowerInvariant();
        var bound = this with { Basis = Basis + "@" + revision };
        return bound.Pin().Value == source[..^40] + revision ? bound : null;
    }

    private bool Valid(bool allowUnpinned)
    {
        if (Version is not (1 or 2) || Basis is not { Length: > 2 and <= 425 } || File is not { Length: > 12 and <= 384 } ||
            !File.EndsWith(".safetensors", StringComparison.Ordinal) || !HubReference.Relative(File) ||
            File.Split('/')[^1].Length <= ".safetensors".Length || HubReference.IsNumberedWeight(File) ||
            Scaling is not ("baked" or "alphaOverRank") ||
            !double.IsFinite(Scale) || Math.Abs(Scale) > 3.4e38 ||
            Alpha is { } a && (Scaling != "alphaOverRank" || !(a is > 0 and <= 3.4e38)))
            return false;
        bool pinned = Basis.Length > 43 && Basis[^41] == '@' && HubReference.Commit(Basis[^40..]);
        if (!pinned && !allowUnpinned) return false;
        string selector = pinned ? Basis[..^41] : Basis;
        if (selector.Length > 384 || (Version == 1 ? BasisFile != null : !ValidCheckpoint(selector))) return false;
        int slash = selector.IndexOf('/');
        if (slash < 1) return false;
        int folder = selector.IndexOf('/', slash + 1);
        if (folder < 0) return HubReference.Repository(selector);
        return HubReference.Repository(selector[..folder]) && HubReference.Relative(selector[(folder + 1)..]) &&
            !selector.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
            !selector.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase) &&
            !selector.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase);
    }

    private bool ValidCheckpoint(string selector)
    {
        if (BasisFile is not { Length: > 0 and <= 384 } || BasisFile.Contains('/') ||
            selector.Length + 1 + BasisFile.Length > 384 || !HubReference.Relative(BasisFile)) return false;
        if (BasisFile.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return BasisFile.Length > ".gguf".Length;
        return BasisFile.EndsWith(".safetensors", StringComparison.Ordinal) &&
            BasisFile.Length > ".safetensors".Length && !HubReference.IsNumberedWeight(BasisFile);
    }

    public void Validate()
    {
        if (!IsValid()) throw new InvalidDataException("Choose a pinned base library, a SafeTensors adapter and finite coefficients.");
    }

    public KeyValuePair<string, string> Pin()
    {
        Validate();
        string selector = Basis[..^41];
        int folder = selector.IndexOf('/', selector.IndexOf('/') + 1);
        string repository = folder < 0 ? selector : selector[..folder];
        return new(selector, repository + "@" + Basis[^40..].ToLowerInvariant());
    }
}

/// <summary>Shared syntax rules for Hub identities. These are remote references,
/// never local paths. Application-specific authorization is checked separately.</summary>
public static partial class HubReference
{
    [GeneratedRegex(@"-[0-9]+-of-[0-9]+\.[^.\/]+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NumberedWeight();

    public static bool IsNumberedWeight(string name) => NumberedWeight().IsMatch(name);
    public static bool Repository(string? repository)
    {
        if (repository is not { Length: > 2 and <= 193 } ||
            repository.Contains("..", StringComparison.Ordinal) || repository.Contains("--", StringComparison.Ordinal) ||
            repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = repository.Split('/');
        return parts.Length == 2 && parts.All(p => p.Length is >= 1 and <= 96 &&
            char.IsAsciiLetterOrDigit(p[0]) && p.All(NameCharacter));
    }

    public static bool Commit(string? revision) => revision is { Length: 40 } && revision.All(char.IsAsciiHexDigit);

    public static bool Relative(string? name) => !string.IsNullOrEmpty(name) &&
        name.All(c => c == '/' || NameCharacter(c)) && name.Split('/').All(component => component is not ("" or "." or ".."));

    private static bool NameCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_';
}
