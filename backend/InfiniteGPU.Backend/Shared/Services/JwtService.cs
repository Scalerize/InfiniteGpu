using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace InfiniteGPU.Backend.Shared.Services;

public sealed class JwtService(IOptions<JwtOptions> options, TimeProvider time)
{
    internal const string StampClaim = "igv";
    private readonly SigningCredentials _credentials = new(
        new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Value.Key)), SecurityAlgorithms.HmacSha256);

    internal static string Fingerprint(string? stamp) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp ?? "")));

    public string GenerateJwtToken(string userId, string? userName, string? email, string? securityStamp = null)
    {
        var name = string.IsNullOrWhiteSpace(userName) ? userId : userName;
        var now = time.GetUtcNow();
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId), new(ClaimTypes.NameIdentifier, userId),
            new(JwtRegisteredClaimNames.UniqueName, name), new(ClaimTypes.Name, name),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                ClaimValueTypes.Integer64),
            new(StampClaim, Fingerprint(securityStamp))
        };
        if (!string.IsNullOrWhiteSpace(email))
        {
            claims.Add(new(JwtRegisteredClaimNames.Email, email));
            claims.Add(new(ClaimTypes.Email, email));
        }
        var config = options.Value;
        var token = new JwtSecurityToken(config.Issuer, config.Audience, claims,
            now.UtcDateTime, now.UtcDateTime.AddDays(config.LifetimeDays), _credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
