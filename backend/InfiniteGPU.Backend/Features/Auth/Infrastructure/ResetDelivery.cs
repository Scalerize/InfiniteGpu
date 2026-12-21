using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using ApplicationUser = InfiniteGPU.Backend.Data.Entities.ApplicationUser;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed class ResetDelivery(AppDbContext db, UserManager<ApplicationUser> users,
    IEmailSender sender, IOptions<FrontendOptions> frontend)
{
    internal async Task DeliverAsync(string normalizedEmail, CancellationToken ct)
    {
        if (await AuthQueries.ResetRecipient(db, normalizedEmail, ct) is not { } target) return;
        var user = new ApplicationUser { Id = target.Id, Email = target.Email, SecurityStamp = target.SecurityStamp };
        ct.ThrowIfCancellationRequested();
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var address = frontend.Value.PasswordResetUrl;
        // The native handler accepts existing protocol queries. Web links use a client-only fragment.
        var separator = address.StartsWith("infinitegpu:", StringComparison.OrdinalIgnoreCase) ? '?' : '#';
        var link = $"{address}{separator}email={Uri.EscapeDataString(target.Email)}&token={Uri.EscapeDataString(token)}";
        var text = $"""
            Someone requested a password reset for your InfiniteGPU account.

            Open this link to choose a new password.
            {link}

            If you did not request a reset, you can ignore this message.
            """;
        await sender.SendAsync(target.Email, "Reset your InfiniteGPU password", text, cancellationToken: ct);
    }

    internal static bool Accepts(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || !url.IsWellFormedOriginalString() ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 ||
            !address.StartsWith($"{url.Scheme}://{url.Host}", StringComparison.OrdinalIgnoreCase)) return false;
        var native = url.Scheme == "infinitegpu" && url.Host == "reset-password" &&
            url.AbsolutePath is "" or "/" && url.IsDefaultPort;
        var web = url.Scheme == "https" && url.IsDefaultPort || url.IsLoopback && url.Scheme == "http";
        return native || web;
    }
}
