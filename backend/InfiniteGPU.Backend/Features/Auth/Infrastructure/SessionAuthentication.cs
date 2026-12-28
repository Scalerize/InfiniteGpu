using System.Security.Claims;
using System.Text;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

public static class SessionAuthentication
{
    public static IServiceCollection AddSessionAuthentication(this IServiceCollection services)
    {
        services.AddOptions<JwtOptions>().BindConfiguration("Jwt").ValidateDataAnnotations()
            .Validate(x => !string.IsNullOrWhiteSpace(x.Key) && Encoding.UTF8.GetByteCount(x.Key) >= 32,
                "Configure a JWT signing secret of at least 32 bytes.").ValidateOnStart();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<JwtService>();
        services.AddSingleton<SocketSessions>();
        services.AddHostedService(sp => sp.GetRequiredService<SocketSessions>());
        services.AddSingleton<SessionStore>();
        services.AddSingleton<IJwtSessionCache>(p => p.GetRequiredService<SessionStore>());
        services.AddScoped<SessionFilter>();
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultForbidScheme = JwtBearerDefaults.AuthenticationScheme;
        }).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((options, config) =>
            {
                var jwt = config.Value;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    RequireSignedTokens = true, RequireExpirationTime = true,
                    ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true,
                    ValidateIssuerSigningKey = true, ValidIssuer = jwt.Issuer, ValidAudience = jwt.Audience,
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256], ClockSkew = TimeSpan.FromSeconds(30),
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key))
                };
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var header = context.Request.Headers.Authorization;
                        if (header.Count > 1) context.Fail("Ambiguous credentials.");
                        else if (context.Request.Path.StartsWithSegments("/taskhub") &&
                            context.Request.Query.TryGetValue("access_token", out var token))
                        {
                            if (token.Count != 1 || string.IsNullOrWhiteSpace(token[0]) ||
                                header.Count != 0 && !string.Equals(header[0], "Bearer " + token[0], StringComparison.Ordinal))
                                context.Fail("Ambiguous credentials.");
                            else context.Token = token[0];
                        }
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = async context =>
                    {
                        var path = context.Request.Path;
                        if (!await IsCurrentAsync(context.HttpContext.RequestServices, context.Principal,
                                context.HttpContext.RequestAborted, path.StartsWithSegments("/api/finance") ||
                                path.StartsWithSegments("/api/auth/api-key") ||
                                path.StartsWithSegments("/api/keys") ||
                                path.StartsWithSegments("/api/account/deletion-requests") ||
                                path.StartsWithSegments("/api/studios"))) context.Fail("Session expired.");
                    }
                };
            });
        return services;
    }

    private static ValueTask<bool> IsCurrentAsync(IServiceProvider services, ClaimsPrincipal? user, CancellationToken ct,
        bool fresh = false)
    {
        if (user?.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } id) return ValueTask.FromResult(false);
        var sessions = services.GetRequiredService<SessionStore>();
        var db = services.GetRequiredService<AppDbContext>();
        var version = user.FindFirstValue(JwtService.StampClaim);
        return fresh ? sessions.FreshAsync(db, id, version, ct) : sessions.AcceptAsync(db, id, version, ct);
    }

    // Long-lived sockets must also notice a password reset or a deactivated account.
    public sealed class SessionFilter(SocketSessions sessions) : IHubFilter
    {
        public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
        {
            var caller = context.Context;
            if (caller.User?.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner ||
                !sessions.Attach(owner, caller.User.FindFirstValue(JwtService.StampClaim), caller))
            {
                caller.Abort();
                return;
            }
            try
            {
                // Close the race between the initial HTTP authentication and group membership.
                if (!await IsCurrentAsync(context.ServiceProvider, caller.User, caller.ConnectionAborted, fresh: true))
                {
                    sessions.Detach(caller);
                    caller.Abort();
                    return;
                }
                await next(context);
            }
            catch
            {
                sessions.Detach(caller);
                throw;
            }
        }

        public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
            Func<HubLifetimeContext, Exception?, Task> next)
        {
            sessions.Detach(context.Context);
            return next(context, exception);
        }

        public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
            Func<HubInvocationContext, ValueTask<object?>> next)
        {
            if (!await IsCurrentAsync(invocation.ServiceProvider, invocation.Context.User, invocation.Context.ConnectionAborted))
            {
                invocation.Context.Abort();
                throw new HubException("Session expired.");
            }
            return await next(invocation);
        }
    }
}
