using System;
using System.Text.Json;
using Core.DTOs;
using Core.Entities;
using Xunit;

namespace CommandCenter.Tests.Unit;

// 8.153 (SEC-05): los campos sensibles de la entidad User no deben salir en el JSON del
// pipeline (System.Text.Json); el resto de la entidad conserva su serializacion normal.
public class UserSerializationTests
{
    private static User BuildUser() => new()
    {
        Id = 7,
        Cedula = "V-12345678",
        Name = "Usuario Sensible",
        Username = "usuario.sensible",
        PasswordHash = "hash-SENSIBLE-XYZ",
        SecurityStamp = "stamp-SENSIBLE-XYZ",
        Role = UserRole.Admin
    };

    [Fact]
    public void Serialize_DoesNotExposePasswordHashOrSecurityStamp()
    {
        string json = JsonSerializer.Serialize(BuildUser()).ToLowerInvariant();

        Assert.DoesNotContain("hash-sensible-xyz", json);
        Assert.DoesNotContain("stamp-sensible-xyz", json);
        Assert.DoesNotContain("passwordhash", json);
        Assert.DoesNotContain("securitystamp", json);
    }

    [Fact]
    public void Serialize_StillExposesNonSensitiveFields()
    {
        string json = JsonSerializer.Serialize(BuildUser());

        Assert.Contains("V-12345678", json);
        Assert.Contains("Usuario Sensible", json);
        Assert.Contains("usuario.sensible", json);
    }

    [Fact]
    public void UserDto_FromEntity_WhenUserIsNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => UserDto.FromEntity(null!));
    }

    [Fact]
    public void UserDto_FromEntity_WhenNameBlank_FallsBackToFullNameAndMapsFields()
    {
        var user = new User
        {
            Id = 11,
            Cedula = "V-99887766",
            Name = "   ",
            FullName = "Ana María Pérez",
            Role = UserRole.Manager,
            IsActive = true
        };

        var dto = UserDto.FromEntity(user);

        Assert.Equal(11, dto.Id);
        Assert.Equal("V-99887766", dto.Cedula);
        Assert.Equal("Ana María Pérez", dto.Name);
        Assert.Equal(UserRole.Manager, dto.Role);
        Assert.True(dto.IsActive);
        Assert.False(dto.CanDirectOverrideManualPrice);
    }

    [Fact]
    public void UserDto_FromEntity_WhenNamePresent_PreservesName()
    {
        var user = new User
        {
            Id = 12,
            Cedula = "V-55443322",
            Name = "ana.perez",
            FullName = "Ana María Pérez",
            Role = UserRole.Cashier,
            IsActive = false
        };

        var dto = UserDto.FromEntity(user);

        Assert.Equal(12, dto.Id);
        Assert.Equal("ana.perez", dto.Name);
        Assert.Equal(UserRole.Cashier, dto.Role);
        Assert.False(dto.IsActive);
    }
}
