using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Core.Tests.Engines;

public sealed class EngineSettingValuesTests
{
    [Fact]
    public void MissingAndBlankValuesFallBackToTheDefault()
    {
        var settings = new Dictionary<string, string> { ["Blank"] = "  " };

        Assert.True(EngineSettingValues.GetBoolean(settings, "Missing", true));
        Assert.True(EngineSettingValues.GetBoolean(settings, "Blank", true));
        Assert.Equal(7, EngineSettingValues.GetInt32(null, "Missing", 7, 0, 10));
        Assert.Null(EngineSettingValues.GetString(settings, "Blank"));
    }

    [Fact]
    public void KeysMatchIgnoringCaseEvenInACaseSensitiveDictionary()
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["trustservercertificate"] = " True ", ["Timeout"] = "30" };

        Assert.True(EngineSettingValues.GetBoolean(settings, "TrustServerCertificate", false));
        Assert.Equal(30, EngineSettingValues.GetInt32(settings, "TIMEOUT", 0, 0, 100));
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    public void InvalidBooleansAreTypedFailures(string value)
    {
        var ex = Assert.Throws<EngineOperationException>(() =>
            EngineSettingValues.GetBoolean(new Dictionary<string, string> { ["Flag"] = value }, "Flag", false));

        Assert.Equal(EngineErrorCodes.InvalidSetting, ex.Code);
        Assert.Contains("Flag", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("1.5")]
    public void InvalidOrOutOfRangeNumbersAreTypedFailures(string value)
    {
        var ex = Assert.Throws<EngineOperationException>(() =>
            EngineSettingValues.GetInt32(new Dictionary<string, string> { ["Timeout"] = value }, "Timeout", 1, 0, 100));

        Assert.Equal(EngineErrorCodes.InvalidSetting, ex.Code);
    }

    [Fact]
    public void FormattingRoundTrips()
    {
        var settings = new Dictionary<string, string>
        {
            ["Flag"] = EngineSettingValues.Format(true),
            ["Number"] = EngineSettingValues.Format(-42),
        };

        Assert.Equal("true", settings["Flag"]);
        Assert.True(EngineSettingValues.GetBoolean(settings, "Flag", false));
        Assert.Equal(-42, EngineSettingValues.GetInt32(settings, "Number", 0, int.MinValue, int.MaxValue));
    }
}
