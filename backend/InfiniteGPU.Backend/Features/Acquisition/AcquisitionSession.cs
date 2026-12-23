using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using InfiniteGPU.Backend.Data;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Acquisition;

public sealed class AcquisitionSession
{
    public Guid Id { get; set; }
    [MaxLength(64)] public required string BrowserHash { get; set; }
    [MaxLength(64)] public string? CodeHash { get; set; }
    public DateTime? CodeUntil { get; set; }
    public string? UserId { get; set; }
    public DateTime ConsentUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public List<AcquisitionTouchpoint> Touchpoints { get; set; } = [];
    public List<AcquisitionEvent> Events { get; set; } = [];

    internal static string? Digest(string? value) =>
        value is { Length: 32 } && value.All(char.IsAsciiHexDigit)
            ? Convert.ToHexString(SHA256.HashData(Convert.FromHexString(value))) : null;

    internal static async Task BindAsync(AppDbContext db, string? code, string userId, DateTime now, CancellationToken ct)
    {
        if (Digest(code) is not { } hash) return;
        // The caller owns the registration transaction. A reused or expired code cannot stop signup.
        var claimed = await db.AcquisitionSessions
            .Where(s => s.CodeHash == hash && s.CodeUntil > now && s.ExpiresUtc > now && s.UserId == null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.CodeHash, (string?)null)
                .SetProperty(s => s.CodeUntil, (DateTime?)null).SetProperty(s => s.UserId, userId), ct);
        if (claimed == 0) return;
        var id = await db.AcquisitionSessions.Where(s => s.UserId == userId).Select(s => s.Id).SingleAsync(ct);
        db.AcquisitionEvents.Add(new() { SessionId = id, Name = "signup", OccurredUtc = now });
        await db.SaveChangesAsync(ct);
    }
}

public sealed class AcquisitionTouchpoint
{
    public long Id { get; set; }
    public Guid SessionId { get; set; }
    public DateTime ArrivedUtc { get; set; }
    [MaxLength(32)] public required string Page { get; set; }
    [MaxLength(128)] public string? Campaign { get; set; }
    [MaxLength(32)] public string? Ad { get; set; }
    public required string Parameters { get; set; }
}

public sealed class AcquisitionEvent
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    [MaxLength(32)] public required string Name { get; set; }
    public DateTime OccurredUtc { get; set; }
    public DateTime? SubmittedUtc { get; set; }
    public DateTime? RetryUtc { get; set; }
    public int Attempts { get; set; }
}
