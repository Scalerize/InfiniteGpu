using InfiniteGPU.Backend.Features.Pricing.Domain;

namespace InfiniteGPU.Backend.Features.Auth.Application;

internal sealed record CreateKey(string Name, bool TemplatesOnly = true, bool Synthetic = false,
    decimal? MonthlyLimitUsd = null, DateTimeOffset? ExpiresAtUtc = null);
internal sealed record IssueKey(string Owner, CreateKey? Definition, Guid? PreviousId);
internal sealed record RevokeKey(string Owner, Guid Id, Guid? Replacement);
internal sealed record KeyPage(string Owner, int Offset);

internal sealed record KeyInfoDto(Guid Id, string? Name, string Prefix, DateTime CreatedAtUtc, DateTime? LastUsedAtUtc,
    DateTime? ExpiresAtUtc, bool IsActive, bool TemplatesOnly, bool Synthetic, int Templates, Guid? RotatedFromId,
    string UsedUsd, string? MonthlyLimitUsd);
internal sealed record KeyListDto(IEnumerable<KeyInfoDto> Items, int? Next);
internal sealed record IssuedKeyDto(Guid Id, string Prefix, string Secret)
{
    public override string ToString() => nameof(IssuedKeyDto);
}
internal sealed record RevokedKeyDto(int Templates);
internal sealed record KeyRow(Guid Id, string? Name, string Prefix, DateTime CreatedAtUtc, DateTime? LastUsedAtUtc,
    DateTime? ExpiresAtUtc, bool IsActive, bool TemplatesOnly, bool Synthetic, decimal? Limit, decimal Used,
    Guid? RotatedFromId, int Templates);
internal sealed record KeyMaterial(Guid Id, string Prefix, string Fingerprint)
{
    public override string ToString() => nameof(KeyMaterial);
}

internal enum KeyOutcome { Success, Invalid, InactiveOwner, Missing, PendingRotation }
internal readonly record struct KeyResult<T>(KeyOutcome Outcome, T? Value = null) where T : class;

internal interface IKeyGenerator
{
    (IssuedKeyDto Response, KeyMaterial Stored) Generate();
}

internal interface IKeyAdministration
{
    ValueTask<KeyRow[]> ListAsync(KeyPage query, DateTime month, CancellationToken ct);
    Task<KeyOutcome> InsertAsync(IssueKey command, KeyMaterial material, CancellationToken ct);
    Task<KeyResult<RevokedKeyDto>> RevokeAsync(RevokeKey command, CancellationToken ct);
}

internal sealed class ManageKeys(IKeyAdministration store, IKeyGenerator generator, TimeProvider time)
{
    internal async Task<KeyListDto?> ListAsync(KeyPage query, CancellationToken ct)
    {
        if (query.Offset is < 0 or > 100000) return null;
        var now = time.GetUtcNow().UtcDateTime;
        var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = await store.ListAsync(query, month, ct);
        return new KeyListDto(rows.Take(50).Select(k => new KeyInfoDto(
            k.Id, k.Name, k.Prefix, k.CreatedAtUtc, k.LastUsedAtUtc, k.ExpiresAtUtc, k.IsActive,
            k.TemplatesOnly, k.Synthetic, k.Templates, k.RotatedFromId, FrozenPrice.Usd(k.Used),
            k.Limit is decimal amount ? FrozenPrice.Usd(amount) : null)), rows.Length > 50 ? query.Offset + 50 : null);
    }

    internal async Task<KeyResult<IssuedKeyDto>> IssueAsync(IssueKey command, CancellationToken ct)
    {
        if (command.PreviousId == null)
        {
            var request = command.Definition;
            if (request?.Name?.Trim() is not { Length: > 0 and <= 128 } name || name.Any(char.IsControl) ||
                request.MonthlyLimitUsd is < .000001m or > 1000000m || request.ExpiresAtUtc <= time.GetUtcNow())
                return new(KeyOutcome.Invalid);
            command = command with { Definition = request with { Name = name } };
        }
        var (response, stored) = generator.Generate();
        var outcome = await store.InsertAsync(command, stored, ct);
        return new(outcome, outcome == KeyOutcome.Success ? response : null);
    }

    internal Task<KeyResult<RevokedKeyDto>> RevokeAsync(RevokeKey command, CancellationToken ct) =>
        store.RevokeAsync(command, ct);
}
