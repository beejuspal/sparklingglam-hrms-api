using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using HRMS.Infrastructure.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace HRMS.Api.Features.Authentication;

public sealed class JwtTokens(IOptions<AuthOptions> options, TimeProvider clock)
{
    public string Create(Guid user, Guid organization, Guid session, long securityVersion, DateTime authenticatedAtUtc, DateTime absoluteExpiresAtUtc)
    {
        var settings = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var expiry = now.AddMinutes(settings.AccessTokenMinutes);
        if (expiry > absoluteExpiresAtUtc) expiry = absoluteExpiresAtUtc;
        var jwt = new JwtSecurityToken(settings.Issuer, settings.Audience,
        [
            new(JwtRegisteredClaimNames.Sub, user.ToString()), new("org", organization.ToString()),
            new("sid", session.ToString()), new("sv", securityVersion.ToString(CultureInfo.InvariantCulture)),
            new("amr", "email-otp"), new("auth_time", new DateTimeOffset(authenticatedAtUtc).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))
        ], now, expiry, new SigningCredentials(new SymmetricSecurityKey(Convert.FromBase64String(settings.JwtSigningKey)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }
}
