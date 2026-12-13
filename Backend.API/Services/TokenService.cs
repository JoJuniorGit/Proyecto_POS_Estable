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

    public string GenerateToken(User user, string scope = "pos:desktop")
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
            new Claim("scope", scope),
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
        else if (!isDevelopment && (jwtKey.Contains("Default_Development_Secret_Key") || jwtKey.Equals("ddf95c83c01224202681eee4525087512ece338e47f4c4897b6c5d72459b8795", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("CRITICAL: Default or historically leaked development JWT secret cannot be used in production. A secure random key must be generated.");
        }

        return Encoding.UTF8.GetBytes(jwtKey);
    }
}