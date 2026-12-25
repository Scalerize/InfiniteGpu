using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Handlers;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.Backend.Features.Finance;

public static class FinanceExtensions
{
    public static IServiceCollection AddFinance(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<StripeKeys>().Bind(configuration.GetSection("Stripe"));
        var finance = configuration.GetRequiredSection("Finance");
        services.AddOptions<FinanceOptions>().Bind(finance)
            .Configure(o => o.FrontendUrl = configuration["Frontend:BaseUrl"])
            .ValidateDataAnnotations()
            .Validate(o => Uri.TryCreate(o.FrontendUrl, UriKind.Absolute, out var url) &&
                string.IsNullOrEmpty(url.UserInfo) && url.IsWellFormedOriginalString() &&
                (url.Scheme == "https" && url.IsDefaultPort || url.IsLoopback && url.Scheme == "http"),
                "Frontend:BaseUrl must be an absolute HTTPS address or a local test URL.")
            .Validate(o => o.RecoveryIntervalSeconds < o.ReplayHours * 3600,
                "The settlement recovery interval must be shorter than the replay window.")
            .ValidateOnStart();

        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        var concurrency = finance.Get<FinanceOptions>()!;
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddConcurrencyLimiter(FinanceAdmission.Requests, limit =>
            {
                limit.PermitLimit = concurrency.ConcurrentRequests;
                limit.QueueLimit = 0;
            });
            options.AddConcurrencyLimiter(FinanceAdmission.Webhooks, limit =>
            {
                limit.PermitLimit = concurrency.ConcurrentWebhooks;
                limit.QueueLimit = 0;
            });
        });
        services.TryAddSingleton<FinanceAdmission>();
        services.TryAddSingleton<IFinanceGateway, StripeGateway>();
        services.TryAddScoped<FinanceStore>();
        services.TryAddScoped<GetFinanceSummaryQueryHandler>();
        services.TryAddScoped<CreateSettlementCommandHandler>();
        services.TryAddScoped<ProcessPaymentCommandHandler>();
        services.TryAddScoped<StripeNotificationHandler>();
        services.AddHostedService<SettlementRecovery>();
        return services;
    }
}
