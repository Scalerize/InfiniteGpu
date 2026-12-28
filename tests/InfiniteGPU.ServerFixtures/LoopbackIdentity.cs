using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace InfiniteGPU.TrainingTests.Integration;

/// <summary>Ephemeral test credentials scoped to this loopback host, independent of production configuration.</summary>
internal sealed class LoopbackIdentity(int lifetimeMinutes = 4)
{
    private const string Issuer = "training-integration-tests";
    private const string Audience = "training-api-loopback";
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));

    public void Configure(IServiceCollection services)
    {
        services.AddAuthentication(options =>
        {
            options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        }).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true,
                ValidateIssuerSigningKey = true, RequireExpirationTime = true,
                ValidIssuer = Issuer, ValidAudience = Audience,
                IssuerSigningKey = _key, ClockSkew = TimeSpan.Zero
            };
        });
    }

    public string Issue(string user)
    {
        var token = new JwtSecurityToken(Issuer, Audience, [new Claim(ClaimTypes.NameIdentifier, user)],
            expires: DateTime.UtcNow.AddMinutes(lifetimeMinutes), signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
