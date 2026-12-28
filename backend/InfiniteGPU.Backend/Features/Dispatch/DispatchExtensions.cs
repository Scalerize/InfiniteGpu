using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.Backend.Features.Dispatch;

public static class DispatchExtensions
{
    public static IServiceCollection AddDispatch(this IServiceCollection services, IConfiguration configuration)
    {
        var dispatch = configuration.GetRequiredSection("Dispatch");
        services.AddOptions<DispatchOptions>()
            .Bind(dispatch)
            .ValidateDataAnnotations()
            .Validate(o => o.LeaseSeconds > 2 * o.SweepSeconds, "Dispatch:LeaseSeconds must exceed two sweep intervals.")
            .Validate(o => o.CandidateWindow >= o.BatchSize, "Dispatch:CandidateWindow must cover Dispatch:BatchSize.")
            .ValidateOnStart();
        // AddHubOptions activates the per-hub limit. Configuring IOptions alone leaves SignalR
        // using the global 32 KiB default, which disconnects workers returning 128 file receipts.
        // Only the envelope gets framing space. CompletionPolicy still checks MaxResultBytes.
        services.AddSignalR().AddHubOptions<TaskHub>(hub =>
            hub.MaximumReceiveMessageSize = dispatch.GetValue<int>(nameof(DispatchOptions.MaxResultBytes)) + 1024L);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<DispatchWakeup>();
        services.TryAddSingleton<ActivationBroker>();
        services.TryAddSingleton<RegionRendezvous>();
        services.TryAddSingleton<IProviderArtifactVerifier, ProviderArtifactVerifier>();
        services.TryAddScoped<DispatchStore>();
        services.TryAddScoped<WorkerRegistry>();
        services.TryAddScoped<TaskAssignmentService>();
        services.AddHostedService<DispatchWorker>();
        return services;
    }
}
