using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Dispatch;

public static class DispatchExtensions
{
    public static IServiceCollection AddDispatch(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DispatchOptions>()
            .Bind(configuration.GetRequiredSection("Dispatch"))
            .ValidateDataAnnotations()
            .Validate(o => o.LeaseSeconds > 2 * o.SweepSeconds, "Dispatch:LeaseSeconds must exceed two sweep intervals.")
            .Validate(o => o.CandidateWindow >= o.BatchSize, "Dispatch:CandidateWindow must cover Dispatch:BatchSize.")
            .ValidateOnStart();
        services.AddOptions<HubOptions<TaskHub>>().Configure<IOptions<DispatchOptions>>((hub, limits) =>
            hub.MaximumReceiveMessageSize = limits.Value.MaxResultBytes + 1024L);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<DispatchWakeup>();
        services.TryAddSingleton<ActivationBroker>();
        services.TryAddSingleton<IProviderArtifactVerifier, ProviderArtifactVerifier>();
        services.TryAddScoped<DispatchStore>();
        services.TryAddScoped<WorkerRegistry>();
        services.TryAddScoped<TaskAssignmentService>();
        services.AddHostedService<DispatchWorker>();
        return services;
    }
}
