using System.Diagnostics;
using System.Security.Claims;
using FluentValidation;
using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Handlers;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Auth.Models;
using InfiniteGPU.Backend.Features.Auth.Recaptcha;
using InfiniteGPU.Backend.Features.Dispatch;
using Microsoft.AspNetCore.Mvc;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Endpoints;

public static partial class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<AuthOptions>>().Value;
        var group = endpoints.MapGroup("/api/auth").WithTags("Auth")
            .WithMetadata(new RequestSizeLimitAttribute(options.MaxBodyBytes))
            .AddEndpointFilter(AuditAsync);
        group.MapRecaptcha();
        var credentials = group.MapGroup("").AllowAnonymous().AddEndpointFilter(AdmitAsync);
        credentials.MapPost("/register", RegisterAsync).WithName("Register")
            .RequireRecaptcha(RecaptchaAction.Register);
        credentials.MapPost("/register/confirm", ConfirmAsync).WithName("ConfirmRegistration");
        credentials.MapPost("/login", LoginAsync).WithName("Login")
            .RequireRecaptcha(RecaptchaAction.Login);
        credentials.MapPost("/forgot-password", ForgotPasswordAsync).WithName("ForgotPassword");
        credentials.MapPost("/reset-password", ResetPasswordAsync).WithName("ResetPassword");
        group.MapPut("/user", UpdateProfileAsync).WithName("UpdateProfile").RequireAuthorization();
        group.MapGet("/session", (ClaimsPrincipal principal, HttpResponse response, IOptionsMonitor<DispatchOptions> dispatch) =>
        {
            response.Headers.CacheControl = "private, no-store";
            return Results.Ok(new
            {
                account = principal.FindFirstValue(ClaimTypes.NameIdentifier),
                phoneSharingEnabled = dispatch.CurrentValue.PhoneSharingEnabled
            });
        }).WithName("DesktopSession").RequireAuthorization();
        MapApiKeyEndpoint(group);
        MapKeys(endpoints, options.MaxBodyBytes);
    }

    private static async Task<IResult> RegisterAsync([FromBody] RegisterCommand request,
        IValidator<RegisterCommand> validator, RegistrationDelivery delivery, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Error(validation.Errors[0].ErrorMessage);
        if (!EmailAddressPolicy.TryNormalize(request.Email, out var address)) return Error("Enter a valid email address.");
        var start = await delivery.StartAsync(request with { Email = address }, ct);
        return start.Status switch
        {
            RegistrationStatus.Sent => Results.Accepted(value: new { start.ChallengeId, start.ResendSeconds }),
            RegistrationStatus.Cooldown => TooMany(),
            _ => Results.Json(new { error = "Couldn’t send the code. Try again later." }, statusCode: 503)
        };
    }

    private static async Task<IResult> ConfirmAsync([FromBody] ConfirmRegistration request,
        IValidator<RegisterCommand> validator, RegisterCommandHandler handler, CancellationToken ct)
    {
        if (request.Account is null || request.ChallengeId == Guid.Empty ||
            request.Code is not { Length: 6 } || !request.Code.All(char.IsAsciiDigit) ||
            !(await validator.ValidateAsync(request.Account, ct)).IsValid ||
            !EmailAddressPolicy.TryNormalize(request.Account.Email, out var address)) return InvalidCode();
        var token = await handler.Handle(request with { Account = request.Account with { Email = address } }, ct);
        return token is null ? InvalidCode() : Results.Ok(new { token });
    }

    private static IResult InvalidCode() =>
        Error("Check the code or request a new one. If you already have an account, sign in.");

    private static async Task<IResult> LoginAsync([FromBody] LoginCommand request,
        IValidator<LoginCommand> validator, LoginCommandHandler handler, CancellationToken ct)
    {
        if (!(await validator.ValidateAsync(request, ct)).IsValid) return InvalidLogin();
        var token = await handler.Handle(request, ct);
        return token is null ? InvalidLogin() : Results.Ok(new { token });
    }

    private static async Task<IResult> ForgotPasswordAsync([FromBody] ForgotPasswordCommand request,
        IValidator<ForgotPasswordCommand> validator, ForgotPasswordCommandHandler handler, CancellationToken ct)
    {
        if (!(await validator.ValidateAsync(request, ct)).IsValid) return Error("Enter a valid email address.");
        if (!handler.Handle(request)) return TooMany();
        return Results.Ok(new { message = "If the account is eligible, you will receive instructions by email." });
    }

    private static async Task<IResult> ResetPasswordAsync([FromBody] ResetPasswordCommand request,
        IValidator<ResetPasswordCommand> validator, ResetPasswordCommandHandler handler, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Error(validation.Errors[0].ErrorMessage);
        return await handler.Handle(request, ct)
            ? Results.Ok(new { message = "Password reset successfully." })
            : Error("Unable to reset the password. Request a new link and try again.");
    }

    private static async Task<IResult> UpdateProfileAsync(ClaimsPrincipal principal,
        [FromBody] UpdateCurrentUserRequest request, IValidator<UpdateCurrentUserRequest> validator,
        UpdateCurrentUserCommandHandler handler, CancellationToken ct)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(id)) return Results.Unauthorized();
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Error(validation.Errors[0].ErrorMessage);
        var profile = await handler.Handle(new UpdateCurrentUserCommand(id, request.FirstName, request.LastName), ct);
        return profile is null ? Results.Forbid() : Results.Ok(profile);
    }

    private static IResult Error(string error) => Results.BadRequest(new { error });
    private static IResult InvalidLogin() => Results.Json(new { error = "Invalid email or password." }, statusCode: 401);
    private static IResult TooMany() => Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: 429);

    private static async ValueTask<object?> AdmitAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var gate = http.RequestServices.GetRequiredService<AuthAdmission>();
        if (!gate.TryEnter(http.Connection.RemoteIpAddress)) return TooMany();
        try { return await next(context); }
        finally { gate.Exit(); }
    }

    private static async ValueTask<object?> AuditAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        var operation = http.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? "Auth";
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("InfiniteGPU.Auth");
        var started = Stopwatch.GetTimestamp();
        var trace = Activity.Current?.TraceId.ToString() ?? http.TraceIdentifier;
        Started(logger, operation, trace);
        var status = 500;
        try
        {
            var result = await next(context);
            var response = result is INestedHttpResult nested ? nested.Result : result;
            status = (response as IStatusCodeHttpResult)?.StatusCode ?? http.Response.StatusCode;
            return result;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            status = 499;
            throw;
        }
        finally { Finished(logger, operation, trace, status, Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }

    [LoggerMessage(7310, LogLevel.Information, "Starting {Operation} on trace {TraceId}")]
    private static partial void Started(ILogger logger, string operation, string traceId);

    [LoggerMessage(7311, LogLevel.Information, "{Operation} on trace {TraceId} ended with HTTP {StatusCode} in {ElapsedMs} ms")]
    private static partial void Finished(ILogger logger, string operation, string traceId, int statusCode, double elapsedMs);
}
