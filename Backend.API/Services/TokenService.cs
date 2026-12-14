using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Core.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Backend.API.Services;

public class TokenService : ITokenService
{
    private readonly SymmetricSecurityKey _securityKey;
    private readonly string _issuer;
    private readonly string _audience;
    private readonly int _expiryMinutes;

    public int ExpiryMinutes => _expiryMinutes;

    public TokenService(IConfiguration configuration, IHostEnvironment? hostEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // El entorno lo decide el host (IHostEnvironment), nunca ASPNETCORE_ENVIRONMENT;
        // sin host se asume produccion (fail-closed).
        bool isDevelopment = hostEnvironment?.IsDevelopment() ?? false;

        _securityKey = new SymmetricSecurityKey(JwtSigningKeyResolver.ResolveKeyBytes(configuration, isDevelopment));
        _issuer = configuration["JwtSettings:Issuer"] ?? "SolucionesPos";
        _audience = configuration["JwtSettings:Audience"] ?? "PosClient";
        var expiryMinutesStr = configuration["JwtSettings:ExpiryMinutes"] ?? "720";
        if (!int.TryParse(expiryMinutesStr, out var expiryMinutes) || expiryMinutes <= 0)
        {
            expiryMinutes = 720;
        }
        _expiryMinutes = expiryMinutes;
    }

    public string GenerateToken(User user)
    {
        var credentials = new SigningCredentials(_securityKey, SecurityAlgorithms.HmacSha256);

        var displayName = string.IsNullOrWhiteSpace(user.Name) ? user.FullName : user.Name;

        if (string.IsNullOrWhiteSpace(user.SecurityStamp))
        {
            user.SecurityStamp = Guid.NewGuid().ToString("N");
        }

        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(ClaimTypes.Name, displayName),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
            new Claim(ClaimTypes.SerialNumber, user.Cedula ?? string.Empty),
            new Claim("security_stamp", user.SecurityStamp),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        if (user.MustChangePassword)
        {
            claims.Add(new Claim("must_change_password", "true"));
        }

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(_expiryMinutes),
            Issuer = _issuer,
            Audience = _audience,
            SigningCredentials = credentials
        };

        var tokenHandler = new JwtSecurityTokenHandler();
        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }
}

/// <summary>
/// Auditoría #3: resolución única de la clave JWT para JwtBearer, <see cref="TokenService"/> y
/// <see cref="AuthorizationTokenService"/>. TokenService es scoped y JwtBearer valida con otra
/// instancia, por lo que en Development sin clave configurada la clave aleatoria se genera UNA
/// sola vez por proceso (nunca la constante histórica hardcodeada).
/// </summary>
internal static class JwtSigningKeyResolver
{
    private static readonly Lazy<string> DevelopmentFallbackKey = new(() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    private static readonly HashSet<string> ForbiddenKeySha256Hashes = new(StringComparer.Ordinal)
    {
        // SHA-256 (lowercase hex) of historical development/leaked JWT secrets
        "227b24c5e56ccd0bf44f8f857de2fd622693e709489553afd58ab7fdf609a9ad",
        "c88f9985bd43e904bafb083b93a417dab7b3798ca1e483090f7d9c1107aaca53",
        "a6e0b29ebaaa560491c752c99c1117b8647e353e736ea0b8af48c361706f958d"
    };

    public static byte[] ResolveKeyBytes(IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var jwtKey = configuration["JWT_SETTINGS_KEY"]
                  ?? configuration["JwtSettings:Key"]
                  ?? Environment.GetEnvironmentVariable("JWT_SETTINGS_KEY");

        if (string.IsNullOrWhiteSpace(jwtKey) || jwtKey.Length < 32)
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException("CRITICAL: JWT Secret Key (JWT_SETTINGS_KEY or JwtSettings:Key) must be configured in production and must be at least 32 characters long.");
            }

            jwtKey = DevelopmentFallbackKey.Value;
        }
        else if (!isDevelopment && IsForbiddenHistoricalKey(jwtKey))
        {
            throw new InvalidOperationException("CRITICAL: Default or historically leaked development JWT secret cannot be used in production. A secure random key must be generated.");
        }

        return Encoding.UTF8.GetBytes(jwtKey);
    }

    private static bool IsForbiddenHistoricalKey(string jwtKey)
    {
        var exactHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(jwtKey)));
        if (ForbiddenKeySha256Hashes.Contains(exactHash))
        {
            return true;
        }

        var lowerKey = jwtKey.ToLowerInvariant();
        return !string.Equals(lowerKey, jwtKey, StringComparison.Ordinal)
            && ForbiddenKeySha256Hashes.Contains(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lowerKey))));
    }
}