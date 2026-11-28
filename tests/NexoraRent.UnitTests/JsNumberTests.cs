using NexoraRent.Core;

namespace NexoraRent.UnitTests;

/// <summary>Expected texts are what Node prints for <c>String(x)</c>.</summary>
public class JsNumberTests
{
    [Theory]
    [InlineData(0d, "0")]
    [InlineData(12.5, "12.5")]
    [InlineData(-3d, "-3")]
    [InlineData(0.1 + 0.2, "0.30000000000000004")]
    [InlineData(1e-6, "0.000001")]
    [InlineData(1.5e-6, "0.0000015")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(1.25e-7, "1.25e-7")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(123456789012345680000d, "123456789012345680000")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1.5e300, "1.5e+300")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(1.7976931348623157e308, "1.7976931348623157e+308")]
    [InlineData(9007199254740993d, "9007199254740992")]
    [InlineData(100d, "100")]
    [InlineData(0.001, "0.001")]
    public void Numbers_are_written_as_javascript_writes_them(double value, string expected) =>
        Assert.Equal(expected, JsNumber.Format(value));

    [Fact]
    public void Non_finite_numbers_are_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => JsNumber.Format(double.NaN));
}
