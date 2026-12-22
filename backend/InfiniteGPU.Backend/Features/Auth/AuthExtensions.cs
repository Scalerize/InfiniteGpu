using InfiniteGPU.Backend.Features.Auth;
using InfiniteGPU.Backend.Features.Newsletter.Application;
using InfiniteGPU.Backend.Features.Newsletter.Infrastructure;
using InfiniteGPU.Backend.Features.Auth.Application;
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
        services.AddOptions<ServiceKeyOptions>().BindConfiguration(ServiceKeyOptions.Section)
            .ValidateDataAnnotations()
            .Validate(o => o.MasterSecret == null && !o.MigrateLegacyOnStartup || ServiceKeyOptions.ValidSecret(o.MasterSecret),
                "ServiceKeys:MasterSecret must be a stable secret of 32 to 1024 characters when migrating API keys.")
            .ValidateOnStart();
        services.TryAddSingleton<ApiKeyProtector>();
        services.AddHostedService<LegacyKeyMigration>();
        services.TryAddScoped<ManageKeys>();
        services.TryAddSingleton<IKeyGenerator, KeyGenerator>();
        services.TryAddScoped<IKeyAdministration, ApiKeyAdministration>();
        services.TryAddSingleton<AuthAdmission>();
        services.TryAddSingleton<UnknownAccountCheck>();
        services.TryAddSingleton<RegistrationSignal>();
        services.TryAddSingleton<IRegistrationSignal>(sp => sp.GetRequiredService<RegistrationSignal>());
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
