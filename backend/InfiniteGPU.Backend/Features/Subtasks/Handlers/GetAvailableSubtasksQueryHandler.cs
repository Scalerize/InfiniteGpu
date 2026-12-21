using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Subtasks.Handlers;

public sealed class GetAvailableSubtasksQueryHandler(AppDbContext db, IOptions<DispatchOptions> options)
{
    public async Task<IReadOnlyList<SubtaskDto>> Handle(GetAvailableSubtasksQuery request,
        CancellationToken ct, DateTime? cursorUtc = null, Guid? cursorId = null, int? take = null)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderUserId)) return [];
        var limit = Math.Clamp(take ?? options.Value.PageSize, 1, options.Value.PageSize);
        return await DispatchQueries.CollectAsync(ProviderListings.Available(db,
            request.ProviderUserId, cursorUtc, cursorId ?? Guid.Empty, limit), ct);
    }
}
