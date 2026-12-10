namespace Auth.Service.Services;

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Auth.Service.Entities;
using Auth.Service.Options;
using B2B.BuildingBlocks.Security;
using Microsoft.IdentityModel.Tokens;

public interface IJwtTokenService
{
    (string AccessToken, DateTime ExpiresAtUtc) GenerateAccessToken(UserEntity user, TenantEntity tenant);
    (string RawRefreshToken, string TokenHash, DateTime ExpiresAtUtc) GenerateRefreshToken();
    string ComputeTokenHash(string rawToken);
    TokenValidationParameters CreateTokenValidationParameters();
}

public sealed class JwtTokenService(JwtAuthOptions options) : IJwtTokenService
{
    private readonly JwtSecurityTokenHandler _tokenHandler = new();

    public (string AccessToken, DateTime ExpiresAtUtc) GenerateAccessToken(UserEntity user, TenantEntity tenant)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(tenant);

        var now = DateTime.UtcNow;
        var expiresAtUtc = now.AddMinutes(Math.Max(5, options.AccessTokenMinutes));
        var signingKey = BuildSymmetricKey();
        var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.Role, user.Role),
            new(B2BClaimTypes.FullName, user.FullName),
            new(B2BClaimTypes.TenantId, tenant.Id.ToString()),
            new(B2BClaimTypes.TenantSlug, tenant.Slug),
            new(B2BClaimTypes.TenantGroupId, tenant.TenantGroupId.ToString()),
            new(B2BClaimTypes.TenantGroupSlug, tenant.TenantGroup?.Slug ?? string.Empty),
            new(B2BClaimTypes.AuthProvider, user.AuthProvider)
        };

        if (user.CustomerId.HasValue)
        {
            claims.Add(new Claim(B2BClaimTypes.CustomerId, user.CustomerId.Value.ToString()));
        }

        var descriptor = new JwtSecurityToken(
            issuer: options.Issuer,
            audience: options.Audience,
            claims: claims,
            notBefore: now,
            expires: expiresAtUtc,
            signingCredentials: credentials);

        var encoded = _tokenHandler.WriteToken(descriptor);
        return (encoded, expiresAtUtc);
    }

    public (string RawRefreshToken, string TokenHash, DateTime ExpiresAtUtc) GenerateRefreshToken()
    {
        var rawBytes = RandomNumberGenerator.GetBytes(48);
        var rawToken = Convert.ToBase64String(rawBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        var hash = ComputeTokenHash(rawToken);
        var expiresAtUtc = DateTime.UtcNow.AddDays(Math.Max(1, options.RefreshTokenDays));
        return (rawToken, hash, expiresAtUtc);
    }

    public string ComputeTokenHash(string rawToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexString(bytes);
    }

    public TokenValidationParameters CreateTokenValidationParameters() =>
        new()
        {
            ValidateIssuer = true,
            ValidIssuer = options.Issuer,
            ValidateAudience = true,
            ValidAudience = options.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = BuildSymmetricKey(),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = ClaimTypes.Role
        };

    private SymmetricSecurityKey BuildSymmetricKey()
    {
        var keyBytes = Encoding.UTF8.GetBytes(options.SigningKey);
        if (keyBytes.Length < 32)
        {
            keyBytes = SHA256.HashData(keyBytes);
        }

        return new SymmetricSecurityKey(keyBytes);
    }
}
