using System;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ClosureCutoffValidatorTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Validate_FutureBeyondTolerance_Throws()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ClosureCutoffValidator.Validate(Now.AddMinutes(6), Now, null));

        Assert.Equal("La fecha de cierre no puede ser en el futuro.", error.Message);
    }

    [Fact]
    public void Validate_MoreThanTwentyFourHoursBack_Throws()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ClosureCutoffValidator.Validate(Now.AddHours(-24).AddMinutes(-1), Now, null));

        Assert.Equal("No se permite registrar cierres con más de 24 horas de retroactividad.", error.Message);
    }

    [Fact]
    public void Validate_BeforePreviousClosure_Throws()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ClosureCutoffValidator.Validate(Now.AddHours(-2), Now, Now.AddHours(-1)));

        Assert.Equal("La fecha de cierre no puede ser anterior o igual al cierre anterior.", error.Message);
    }

    [Fact]
    public void Validate_ValidBackdate_DoesNotThrow()
    {
        ClosureCutoffValidator.Validate(Now.AddHours(-2), Now, Now.AddHours(-3));
    }
}
