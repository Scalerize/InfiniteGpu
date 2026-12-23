using InfiniteGPU.Backend.Features.Subtasks.Handlers;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

public static class SubtaskExtensions
{
    public static IServiceCollection AddSubtaskHandlers(this IServiceCollection services)
    {
        services.TryAddScoped<GetAvailableSubtasksQueryHandler>();
        services.TryAddScoped<GetDeviceSubtasksQueryHandler>();
        services.TryAddScoped<ProviderDashboardHandler>();
        services.TryAddScoped<AcceptSubtaskCommandHandler>();
        services.TryAddScoped<ClaimNextSubtaskCommandHandler>();
        services.TryAddScoped<CompleteSubtaskCommandHandler>();
        return services;
    }
}
