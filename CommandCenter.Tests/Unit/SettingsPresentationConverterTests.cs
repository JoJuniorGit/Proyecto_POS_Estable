using Desktop.Client.Converters;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SettingsPresentationConverterTests
{
    [Theory]
    [InlineData("(UTC-04:00) Caracas", "Caracas")]
    [InlineData("(UTC+01:00) Amsterdam, Berlin, Bern, Rome, Stockholm, Vienna", "Amsterdam, Berlin, Bern, Rome, Stockholm, Vienna")]
    [InlineData("Caracas", "Caracas")]
    public void FriendlyTimeZoneName_RemovesTheTechnicalOffset(string stored, string expected)
    {
        Assert.Equal(expected, TimeZoneFriendlyNameConverter.FriendlyName(stored));
    }
}
