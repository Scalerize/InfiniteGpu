using InfiniteGPU.Backend.Data;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Availability.Infrastructure;

internal static class SchemaProbe
{
    private sealed record Schema(bool PersonalOnly, bool Personal, bool Mixed, long Capacity, string? Runtime, string? Digest, DateTime? Release,
        DateTime? Reservation, Guid? Retry, Guid? Pending, Guid? Direct, string? Offer,
        int Kind, Guid Studio, Guid Turn, int Template, int Version, Guid? Upload, Guid? Item, string? KeyPrefix,
        decimal RegionHold, DateTime? RegionExpiry, long? RegionOutput, DateTime? PendingReview,
        Guid? LatestTask, bool Stopped, string? ToolPolicy, string? ToolContext, Guid? Root, Guid? Previous);

    // TOP (0) requires SQL Server to resolve the columns and permissions, even on a new,
    // empty database. It never fetches a device, task, lease or payment record.
    private static readonly Func<AppDbContext, IAsyncEnumerable<Schema>> CheckSchema =
        EF.CompileAsyncQuery((AppDbContext db) =>
            db.Devices.AsNoTracking().OrderBy(d => d.Id).Select(device => new Schema(
                device.PersonalOnly,
                db.Tasks.OrderBy(t => t.Id).Select(t => t.Personal).FirstOrDefault(),
                db.Tasks.OrderBy(t => t.Id).Select(t => t.Mixed).FirstOrDefault(),
                device.LanguageMemoryBytes,
                device.PipelineRuntime,
                db.Tasks.Where(t => t.PricingJson != null).OrderBy(t => t.Id).Select(t => t.SubmissionSha256).FirstOrDefault(),
                db.ExecutionLeases.OrderBy(l => l.Id).Select(l => l.ReleasedAtUtc).FirstOrDefault(),
                db.Settlements.OrderBy(s => s.Id).Select(s => s.ReservedAtUtc).FirstOrDefault(),
                db.Subtasks.IgnoreQueryFilters().OrderBy(s => s.Id).Select(s => s.ReplacedById).FirstOrDefault(),
                db.Subtasks.IgnoreQueryFilters().OrderBy(s => s.Id).Select(s => s.PendingActivationId).FirstOrDefault(),
                db.Subtasks.IgnoreQueryFilters().OrderBy(s => s.Id).Select(s => s.DirectActivationId).FirstOrDefault(),
                db.Subtasks.IgnoreQueryFilters().OrderBy(s => s.Id).Select(s => s.ActivationOfferJson).FirstOrDefault(),
                db.RequestTemplates.OrderBy(t => t.Id).Select(t => (int)t.Kind).FirstOrDefault(),
                db.StudioConversations.OrderBy(c => c.Id).Select(c => c.Id).FirstOrDefault(),
                db.StudioTurns.OrderBy(t => t.TaskId).Select(t => t.TaskId).FirstOrDefault(),
                db.RequestTemplates.OrderBy(t => t.Id).Select(t => t.Revision).FirstOrDefault(),
                db.TemplateVersions.OrderBy(t => t.TemplateId).Select(t => t.Version).FirstOrDefault(),
                db.TemplateUploads.OrderBy(u => u.Id).Select(u => u.TaskId).FirstOrDefault(),
                db.TaskItems.OrderBy(i => i.TaskId).Select(i => i.ResultSubtaskId).FirstOrDefault(),
                db.ApiKeys.OrderBy(k => k.Id).Select(k => k.Prefix).FirstOrDefault(),
                db.RegionSessions.OrderBy(s => s.Id).Select(s => s.ReservedUsd).FirstOrDefault(),
                db.Tasks.OrderBy(t => t.Id).Select(t => t.RegionExpiresAtUtc).FirstOrDefault(),
                db.Tasks.OrderBy(t => t.Id).Select(t => t.RegionMaxOutputBytes).FirstOrDefault(),
                db.ReviewRequests.OrderBy(r => r.Id).Select(r => r.NextAttemptUtc).FirstOrDefault(),
                db.StudioTurns.OrderBy(t => t.TaskId).Select(t => t.LatestTaskId).FirstOrDefault(),
                db.StudioTurns.OrderBy(t => t.TaskId).Select(t => t.Stopped).FirstOrDefault(),
                db.Tasks.OrderBy(t => t.Id).Select(t => t.ToolPolicyJson).FirstOrDefault(),
                db.Tasks.OrderBy(t => t.Id).Select(t => t.ToolContextJson).FirstOrDefault(),
                db.Tasks.OrderBy(t => t.Id).Select(t => t.ToolRootId).FirstOrDefault(),
                db.Tasks.OrderBy(t => t.Id).Select(t => t.PreviousToolTaskId).FirstOrDefault())).Take(0));

    internal static async Task VerifyAsync(AppDbContext db, CancellationToken ct)
    {
        await using var cursor = CheckSchema(db).GetAsyncEnumerator(ct);
        if (await cursor.MoveNextAsync())
            throw new InvalidOperationException("The schema probe returned an unexpected row.");
    }
}
