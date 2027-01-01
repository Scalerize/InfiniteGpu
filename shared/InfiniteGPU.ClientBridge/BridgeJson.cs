using InfiniteGPU.Contracts.Models;
using System.Text.Json.Serialization;

namespace InfiniteGPU.ClientBridge;

public sealed record ClientUser(string Id, string Role, string? Email = null, string? UserName = null,
    string? FirstName = null, string? LastName = null)
{
    public override string ToString() => nameof(ClientUser);
}

public sealed record ClientSession(ClientUser User, string Token)
{
    internal bool IsValid => User is { Id.Length: > 0 and <= 256, Role: "Provider" or "Requestor" or "Admin" } &&
        !User.Id.Any(char.IsWhiteSpace) && !User.Id.Any(char.IsControl) &&
        Token is { Length: > 0 and <= 16384 } && Token.All(c => c is >= '!' and <= '~');

    public override string ToString() => nameof(ClientSession);
}

public sealed record SessionUpdate(long Revision, ClientUser? User, string? Token)
{
    internal ClientSession? Validate()
    {
        if (Revision is < 1 or > 9_007_199_254_740_991 || (User == null) != (Token == null))
            throw new BridgeException(BridgeError.InvalidMessage);
        if (User == null) return null;
        var session = new ClientSession(User, Token!);
        if (!session.IsValid) throw new BridgeException(BridgeError.InvalidMessage);
        return session;
    }

    public override string ToString() => nameof(SessionUpdate);
}

public sealed record ShareSettings(int RamGiB, int CacheGiB, int Threads, bool Direct, bool Accelerators,
    decimal MinimumGrossHourly, int ConsentVersion);

public sealed record ShareRequest(bool Enabled, long Generation, ShareSettings? Preferences = null)
{
    public void Validate(long currentGeneration, int ramGiB, int cacheGiB, int threads)
    {
        if (Generation != currentGeneration || Generation < 0 ||
            Enabled && Preferences == null ||
            Preferences is { } p && (p.ConsentVersion != 2 || p.MinimumGrossHourly is < 0 or > 1000 ||
                p.RamGiB is < 1 or > 1024 || p.RamGiB > ramGiB || p.CacheGiB is < 1 or > 4096 || p.CacheGiB > cacheGiB ||
                p.Threads is < 1 or > 1024 || p.Threads > threads))
            throw new BridgeException(BridgeError.InvalidMessage);
    }
}

public sealed record ThemeRequest(bool IsDark, bool? FollowSystem = null);
public sealed record CancelImportRequest(Guid TaskId);
public sealed record DecodeTextRequest(Guid TaskId, PinnedTokenDecoder Source, int[] TokenIds)
{
    internal void Validate()
    {
        if (TaskId == Guid.Empty || Source?.Decoder is not { } decoder || !decoder.IsValid() ||
            TokenIds is not { Length: > 0 and <= 128 } || TokenIds.Length > decoder.MaxNewTokens ||
            Array.Exists(TokenIds, id => (uint)id >= (uint)decoder.VocabSize))
            throw new BridgeException(BridgeError.InvalidMessage);
    }
}

public sealed record FileRequest(Guid Id, string Reference)
{
    public ArtifactAddress Address() => Id != Guid.Empty && ArtifactReference.TryParse(Reference, out var address)
        ? address : throw new BridgeException(BridgeError.InvalidMessage);

    public override string ToString() => nameof(FileRequest);
}

public sealed record CancelFileRequest(Guid Id);
public sealed record StripeRequest(string Url)
{
    public Uri Destination() => BridgeOrigin.StripeDestination(Url) ?? throw new BridgeException(BridgeError.InvalidMessage);
    public override string ToString() => nameof(StripeRequest);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    MaxDepth = 32, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(BridgeEnvelope))]
[JsonSerializable(typeof(VerifiedIdentity))]
internal partial class BridgeWireJson : JsonSerializerContext;

public sealed record VerifiedIdentity(string Account, bool PhoneSharingEnabled = false)
{
    public override string ToString() => nameof(VerifiedIdentity);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    MaxDepth = 32, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(BridgeContract))]
[JsonSerializable(typeof(ClientSession))]
[JsonSerializable(typeof(SessionUpdate))]
[JsonSerializable(typeof(ToolCommand))]
[JsonSerializable(typeof(ShareRequest))]
[JsonSerializable(typeof(ThemeRequest))]
[JsonSerializable(typeof(DecodeTextRequest))]
[JsonSerializable(typeof(CancelImportRequest))]
[JsonSerializable(typeof(FileRequest))]
[JsonSerializable(typeof(CancelFileRequest))]
[JsonSerializable(typeof(StripeRequest))]
public partial class BridgeJson : JsonSerializerContext;
