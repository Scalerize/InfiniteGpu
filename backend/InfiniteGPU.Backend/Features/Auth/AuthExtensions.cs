using InfiniteGPU.Backend.Features.Auth;
using InfiniteGPU.Backend.Features.Auth.Handlers;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

public static class AuthExtensions
{
    public static IServiceCollection AddAuthHandlers(this IServiceCollection services)
    {
        services.AddOptions<FrontendOptions>()
            .Validate(o => ResetDelivery.Accepts(o.PasswordResetUrl), "Invalid Frontend:PasswordResetUrl.")
            .ValidateOnStart();
        services.AddOptions<AuthOptions>().BindConfiguration("Auth")
            .ValidateDataAnnotations()
            .Validate(o => o.MaxTrackedKeys >= o.ResetQueueCapacity,
                "Auth:MaxTrackedKeys must cover Auth:ResetQueueCapacity.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AuthAdmission>();
        services.TryAddSingleton<UnknownAccountCheck>();
        services.TryAddScoped<AuthStore>();
        services.TryAddScoped<ResetDelivery>();
        services.TryAddScoped<LoginCommandHandler>();
        services.TryAddScoped<RegisterCommandHandler>();
        services.TryAddScoped<ForgotPasswordCommandHandler>();
        services.TryAddScoped<ResetPasswordCommandHandler>();
        services.TryAddScoped<UpdateCurrentUserCommandHandler>();
        services.AddHostedService<ResetDeliveryWorker>();
        return services;
    }
}
