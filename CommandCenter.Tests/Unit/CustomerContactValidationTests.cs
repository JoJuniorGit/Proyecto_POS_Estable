using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Core.DTOs;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato de validación del contacto de clientes (PUT/POST): el formato que la UI marca como
/// válido (RIF J-53165465, teléfono 0426-8888888, nombre de 50 caracteres con signos) debe ser
/// aceptado por el DTO, y los errores deben ser mensajes de campo en español.
/// </summary>
public class CustomerContactValidationTests
{
    private static List<ValidationResult> Validate(UpdateCustomerDto dto)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(dto, new ValidationContext(dto), results, validateAllProperties: true);
        return results;
    }

    private static UpdateCustomerDto ValidDto() => new()
    {
        CedulaOrRif = "J-53165465",
        Name = "Comercial Los Andes, C.A. & Hnos - 15 X",
        Phone = "0426-8888888",
        Address = null
    };

    [Theory]
    [InlineData("0426-8888888")]
    [InlineData("04268888888")]
    [InlineData("0212-1234567")]
    [InlineData("02121234567")]
    [InlineData("+584121234567")]
    [InlineData("")]
    [InlineData("   ")]
    public void UpdateCustomerDto_AcceptsVenezuelanAndFormattedPhoneFormats(string phone)
    {
        var dto = ValidDto();
        dto.Phone = phone;

        Assert.Empty(Validate(dto));
    }

    [Theory]
    [InlineData("no-es-telefono")]
    [InlineData("0412-12345")]
    [InlineData("9999-1234567")]
    public void UpdateCustomerDto_InvalidPhone_ReturnsSpanishFieldError(string phone)
    {
        var dto = ValidDto();
        dto.Phone = phone;

        var results = Validate(dto);

        var error = Assert.Single(results, result => result.MemberNames.Contains(nameof(UpdateCustomerDto.Phone)));
        Assert.Contains("Formato de teléfono inválido", error.ErrorMessage);
        Assert.Contains("0412-1234567", error.ErrorMessage);
    }

    [Fact]
    public void UpdateCustomerDto_Accepts50CharBusinessNameAndOptionalWhitespaceAddress()
    {
        var dto = ValidDto();
        dto.Name = ("Comercial Los Andes, C.A. & Hnos - " + new string('X', 50)).Substring(0, 50);
        dto.Address = "   ";

        Assert.Equal(50, dto.Name.Length);
        Assert.Empty(Validate(dto));
    }

    [Theory]
    [InlineData("A")]
    [InlineData("Esta razón social supera ampliamente los cincuenta caracteres")]
    public void UpdateCustomerDto_NameOutside2To50Chars_ReturnsSpanishFieldError(string name)
    {
        var dto = ValidDto();
        dto.Name = name;

        var results = Validate(dto);

        var error = Assert.Single(results, result => result.MemberNames.Contains(nameof(UpdateCustomerDto.Name)));
        Assert.Equal("El nombre debe tener entre 2 y 50 caracteres.", error.ErrorMessage);
    }

    [Fact]
    public void UpdateCustomerDto_InvalidCedulaOrRif_ReturnsSpanishFieldError()
    {
        var dto = ValidDto();
        dto.CedulaOrRif = "XYZ-123";

        var results = Validate(dto);

        var error = Assert.Single(results, result => result.MemberNames.Contains(nameof(UpdateCustomerDto.CedulaOrRif)));
        Assert.Equal("Formato de cédula o RIF inválido.", error.ErrorMessage);
    }

    [Theory]
    [InlineData("J-53165465")]
    [InlineData("J-12345678-9")]
    [InlineData("G-1234567")]
    [InlineData("P-1234567")]
    [InlineData("V-12345678")]
    [InlineData("E-1234567")]
    public void UpdateCustomerDto_AcceptsOfficialRifPrefixes(string cedulaOrRif)
    {
        var dto = ValidDto();
        dto.CedulaOrRif = cedulaOrRif;

        Assert.Empty(Validate(dto));
    }
}
