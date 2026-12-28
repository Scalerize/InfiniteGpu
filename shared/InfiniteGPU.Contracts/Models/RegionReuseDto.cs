using System.Security.Cryptography;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Session-specific identities of the complete ONNX and ordered NPY files, including their headers.</summary>
public sealed record RegionSourceDigests(string Graph, string[] Inputs)
{
    public const int Version = 2;
    // Per physical lease. A larger logical program must be partitioned before upload.
    public const int MaximumPorts = RegionProgramLimits.Ports;
    public const int MaximumSourceFiles = MaximumPorts + 1;

    public bool Valid(int inputCount) => ValidHash(Graph) && Inputs is { Length: <= MaximumPorts } &&
        Inputs.Length == inputCount && Inputs.All(ValidHash);

    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    // Providers never need the requester's quote id or a cross-session tensor fingerprint.
    public static Guid ScopeFor(Guid quoteId, string? phase = null)
    {
        // Never use forward state to satisfy a backward grant.
        byte[] source = phase switch
        {
            null or "inference" => quoteId.ToByteArray(),
            "forward" => [.. quoteId.ToByteArray(), 1],
            "backward" => [.. quoteId.ToByteArray(), 2],
            _ => throw new ArgumentOutOfRangeException(nameof(phase))
        };
        return new(SHA256.HashData(source).AsSpan(0, 16));
    }

    public static string Compute(Guid scope, ReadOnlySpan<byte> file)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(file, digest);
        return FromSha256(scope, digest);
    }

    // The server can bind a result already verified by its producing lease without
    // downloading the file. The consumer verifies the exact same digest over its bytes.
    public static string FromSha256(Guid scope, ReadOnlySpan<byte> digest)
    {
        if (scope == Guid.Empty || digest.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("Expected a complete region file digest.");
        Span<byte> content = stackalloc byte[16 + SHA256.HashSizeInBytes];
        scope.TryWriteBytes(content);
        digest.CopyTo(content[16..]);
        return Convert.ToHexString(SHA256.HashData(content));
    }
}

/// <summary>Lease metadata issued by the server from the authorized session and measured storage sizes.</summary>
public sealed record RegionReuseDto(Guid Scope, DateTimeOffset ExpiresAtUtc, RegionSourceDigests Sources,
    long GraphBytes, long InputBytes, Guid SourceSubtaskId)
{
    public RegionOutputGrant? PreviousOutputs { get; init; }

    // A replacement attempt writes its own outputs but must read the original, immutable sources.
    // Only the server-issued manifest can supply this identifier, never the parameter JSON.
    public bool ValidFor(Guid taskId, long maxGraphBytes, long maxInputBytes) =>
        taskId != Guid.Empty && Scope != Guid.Empty && SourceSubtaskId != Guid.Empty &&
        Sources?.Inputs != null && Sources.Valid(Sources.Inputs.Length) &&
        GraphBytes > 0 && GraphBytes <= maxGraphBytes && InputBytes >= 0 && InputBytes <= maxInputBytes &&
        (InputBytes == 0) == (Sources.Inputs.Length == 0) &&
        (PreviousOutputs is not { } prior || prior.TaskId != taskId && prior.Outputs != null &&
            (new RegionSourceReuse(prior.TaskId, false, []) { Outputs = prior.Outputs }).Valid(Sources.Inputs.Length));

    public TimeSpan Remaining(DateTimeOffset now)
    {
        var duration = ExpiresAtUtc - now;
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(10))
            throw new InvalidDataException("Invalid region deadline.");
        return duration;
    }
}

/// <summary>Only these input slots may consume retained output bytes. No prior lease or storage credential is shared.</summary>
public sealed record RegionOutputGrant(Guid TaskId, RegionOutputReference[] Outputs);

/// <summary>A binding by tensor name under the previous task. The server resolves the winning attempt.</summary>
public sealed record RegionOutputReference(int Input, string Output);

/// <summary>Retire only the retained state of the last matching grant. This is never a cancellation command.</summary>
public sealed record RegionReleaseDto(Guid Scope, DateTimeOffset ExpiresAtUtc, Guid LeaseId,
    Guid DeviceId, string ProviderUserId);

/// <summary>Read-only request for unchanged positions of the immediately previous region. Never an arbitrary URL.</summary>
public sealed record RegionSourceReuse(Guid PreviousTaskId, bool Graph, int[] Inputs)
{
    public const string Unavailable = "region_source_unavailable";
    public RegionOutputReference[]? Outputs { get; init; }

    public bool Valid(int count)
    {
        const int ports = RegionSourceDigests.MaximumPorts;
        if (PreviousTaskId == Guid.Empty || count is < 0 or > ports || Inputs is not { Length: <= ports } ||
            Outputs is { Length: 0 or > ports } || !Graph && Inputs.Length == 0 && Outputs == null)
            return false;
        int previous = -1;
        foreach (int index in Inputs)
        {
            if (index <= previous || index >= count) return false;
            previous = index;
        }
        if (Outputs == null) return true;
        previous = -1;
        foreach (var binding in Outputs)
        {
            if (binding == null || binding.Input <= previous || binding.Input >= count ||
                Array.BinarySearch(Inputs, binding.Input) >= 0 || !ArtifactReference.ValidName(binding.Output))
                return false;
            previous = binding.Input;
        }
        return true;
    }

    public bool Includes(int position) => position == 0 ? Graph :
        Array.BinarySearch(Inputs, position - 1) >= 0 || OutputFor(position) != null;

    public string? OutputFor(int position) => Outputs?.FirstOrDefault(o => o.Input == position - 1)?.Output;
}
