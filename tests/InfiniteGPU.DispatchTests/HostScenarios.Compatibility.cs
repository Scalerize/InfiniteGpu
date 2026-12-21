using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Backend.Features.Finance;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record HistoricalAccount(string Id, string? Email, string? Password, string? Stamp, string? Version,
        string? Connected, string? External, decimal Balance, Guid KeyId, string Value, bool Active);
    private static readonly Func<AppDbContext, string, CancellationToken, Task<HistoricalAccount>> HistoricalAccountById =
        EF.CompileAsyncQuery((AppDbContext db, string id, CancellationToken ct) =>
            db.ApiKeys.Where(k => k.UserId == id)
                .Select(k => new HistoricalAccount(k.UserId, k.User.Email, k.User.PasswordHash, k.User.SecurityStamp,
                    k.User.ConcurrencyStamp, k.User.StripeConnectedAccountId, k.User.StripeExternalAccountId,
                    k.User.Balance, k.Id, k.Key, k.IsActive)).Single());

    // Exact claim set of the former JwtService. Use only a newly generated signing key
    // and synthetic identities from this disposable LocalDB catalogue.
    private static string HistoricalJwt(JwtOptions options, Entity.ApplicationUser user)
    {
        Claim[] claims =
        [
            new(JwtRegisteredClaimNames.Sub, user.Id), new(ClaimTypes.NameIdentifier, user.Id),
            new(JwtRegisteredClaimNames.UniqueName, user.UserName!), new(ClaimTypes.Name, user.UserName!),
            new(JwtRegisteredClaimNames.Email, user.Email!), new(ClaimTypes.Email, user.Email!)
        ];
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Key));
        var token = new JwtSecurityToken(options.Issuer, options.Audience, claims,
            expires: DateTime.Now.AddDays(7), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    internal async Task RunCompatibilityAsync()
    {
        const string email = "historical-owner@example.invalid";
        var password = NewPassword();
        var user = new Entity.ApplicationUser
        {
            UserName = "historical", NormalizedUserName = "HISTORICAL", Email = email,
            NormalizedEmail = email.ToUpperInvariant(), Balance = 55.212345m, LockoutEnabled = true, IsActive = true,
            SecurityStamp = RandomNumberGenerator.GetHexString(32), StripeConnectedAccountId = "acct_historical",
            StripeExternalAccountId = "ba_historical"
        };
        user.PasswordHash = new PasswordHasher<Entity.ApplicationUser>().HashPassword(user, password);
        var keyId = Guid.NewGuid();
        var value = $"pk-{user.Id[..8]}-{keyId:N}";
        user.ApiKeys.Add(new Entity.ApiKey { Id = keyId, UserId = user.Id, Key = value, Prefix = value[..16] });
        await using var db = database.Open();
        db.Users.Add(user);
        await SaveAsync(db);
        var before = await HistoricalAccountById(db, user.Id, _ct);

        var gateway = new FakeGateway();
        var shared = RandomNumberGenerator.GetHexString(64);
        void Configure(IConfiguration cfg, bool legacy)
        {
            cfg["Jwt:Key"] = shared;
            cfg["Jwt:AcceptLegacySessions"] = legacy.ToString();
            cfg["Stripe:SecretKey"] = "sk_test_" + RandomNumberGenerator.GetHexString(32);
        }

        string original;
        await using (var pre = await StartHostAsync(gateway, false, configure: cfg => Configure(cfg, true)))
        {
            using var client = HostClient(pre);
            original = HistoricalJwt(pre.Services.GetRequiredService<IOptions<JwtOptions>>().Value, user);
            using var key = await HostRequestAsync(client, "/api/auth/api-key", original);
            Require(key.IsSuccessStatusCode && await FieldAsync(key, "apiKey") == value);
            await pre.StopAsync(_ct);
        }
        await using var app = await StartHostAsync(gateway, false, configure: cfg => Configure(cfg, false));
        try
        {
            using var http = HostClient(app);
            var options = app.Services.GetRequiredService<IOptions<StripeKeys>>().Value;
            Require(options is { Configured: true, ConnectConfigured: true, Live: false });
            foreach (var route in new[] { "/api/auth/api-key", "/api/finance/summary", "/api/tasks/my-tasks" })
            {
                using var denied = await HostRequestAsync(http, route, original);
                Require(denied.StatusCode == HttpStatusCode.Unauthorized);
            }
            using (var denied = await HostRequestAsync(http, "/taskhub/negotiate?negotiateVersion=1", original, new { }))
                Require(denied.StatusCode == HttpStatusCode.Unauthorized);
            using (var denied = await HostRequestAsync(http, TopUp, original, new { requestId = Guid.NewGuid(), amount = 40 }))
                Require(denied.StatusCode == HttpStatusCode.Unauthorized && gateway.Cards.IsEmpty);
            Require(await HistoricalAccountById(db, user.Id, _ct) == before);

            using var login = await http.PostAsJsonAsync("/api/auth/login", new { email, password }, _ct);
            Require(login.StatusCode == HttpStatusCode.OK);
            var current = await FieldAsync(login, "token");
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(current);
            Require(jwt.Subject == user.Id && jwt.Claims.Single(c => c.Type == JwtService.StampClaim).Value ==
                JwtService.Fingerprint(before.Stamp));
            using var access = await HostRequestAsync(http, "/api/auth/api-key", current);
            Require(access.StatusCode == HttpStatusCode.OK && await FieldAsync(access, "apiKey") == before.Value);
            using var wallet = await HostRequestAsync(http, "/api/finance/summary", current);
            Require(wallet.StatusCode == HttpStatusCode.OK);
            using var models = await HostRequestAsync(http, "/v1/models", before.Value);
            Require(models.IsSuccessStatusCode);
            await using var scope = app.Services.CreateAsyncScope();
            var keys = scope.ServiceProvider.GetRequiredService<ApiKeyAuthenticationService>();
            Require(await keys.AuthenticateAsync(new HeaderDictionary { ["X-Api-Key"] = value }, _ct) == user.Id);
            Require(await keys.AuthenticateAsync(new HeaderDictionary { ["X-Api-Key"] = value.ToUpperInvariant() }, _ct) is null);
            Require(await HistoricalAccountById(db, user.Id, _ct) == before);
            Console.WriteLine("PASS former JWT accepted only with opt-in, 401 after cutover, historical password and API key " +
                "still work, same owner, Identity hash, stamps, account links and 6-decimal balance.");

            // Finance's compiled queries are bound to the SQL model of the hosted API.
            await LegacyStripeAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), http, gateway, user, current);
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
