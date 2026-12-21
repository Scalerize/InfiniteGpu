using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Subtasks.Handlers;

public sealed class GetDeviceSubtasksQueryHandler(AppDbContext db, IOptions<DispatchOptions> options)
{
    public async Task<IReadOnlyList<SubtaskDto>> Handle(GetDeviceSubtasksQuery request,
        CancellationToken ct, DateTime? cursorUtc = null, Guid? cursorId = null, int? take = null)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderUserId) ||
            string.IsNullOrWhiteSpace(request.DeviceIdentifier) || request.DeviceIdentifier.Length > 128) return [];
        var limit = Math.Clamp(take ?? options.Value.PageSize, 1, options.Value.PageSize);
        return await DispatchQueries.CollectAsync(ProviderListings.DeviceHistory(db,
            request.ProviderUserId, request.DeviceIdentifier, cursorUtc, cursorId ?? Guid.Empty, limit), ct);
    }
}
