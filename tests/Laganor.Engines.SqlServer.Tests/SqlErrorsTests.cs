using Laganor.Core.Preflight;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class SqlErrorsTests
{
    [Theory]
    [InlineData(true, 5011, 5069)]
    [InlineData(true, 3701)]
    [InlineData(false, 5061, 5069)]
    [InlineData(false, 1205)]
    public void OnlyAMissingPermissionCountsAsARefusedRemoval(bool refused, params int[] numbers)
        => Assert.Equal(refused, SqlErrors.IsRemovalRefused(numbers.Select(n => new SqlErrorInfo(n, ""))));

    [Theory]
    [InlineData(3211, "10 percent processed.", 10)]
    [InlineData(3211, "100 percent processed.", 100)]
    [InlineData(3211, "5 Prozent verarbeitet.", 5)]
    [InlineData(3211, "45 pour cent trait\u00E9s.", 45)]
    public void PercentIsReadFromMessage3211InAnyLanguage(int number, string message, int expected)
    {
        Assert.True(SqlErrors.TryParsePercent(number, message, out var percent));
        Assert.Equal(expected, percent);
    }

    [Theory]
    [InlineData(4035, "Processed 344 pages for database 'model', file 'modeldev' on file 1.")]
    [InlineData(3014, "BACKUP DATABASE successfully processed 346 pages in 0.052 seconds (51.908 MB/sec).")]
    [InlineData(3211, "")]
    [InlineData(3211, null)]
    [InlineData(3211, "no number")]
    public void OtherMessagesAreNotProgress(int number, string? message)
        => Assert.False(SqlErrors.TryParsePercent(number, message, out _));

    [Theory]
    [InlineData("Cannot open backup device '/x/y.bak'. Operating system error 2(The system cannot find the file specified.).", 2)]
    [InlineData(@"Cannot open backup device '\\files\share\a.bak'. Operating system error 53(The network path was not found.).", 53)]
    [InlineData("The operating system returned the error '5(Access is denied.)' while attempting 'CreateFileW'.", 5)]
    [InlineData("BACKUP DATABASE is terminating abnormally.", 0)]
    [InlineData(null, 0)]
    public void OperatingSystemErrorIsExtracted(string? message, int expected)
        => Assert.Equal(expected, SqlErrors.OperatingSystemError(message));

    [Theory]
    [InlineData(5, PreflightFindings.ServerWriteAccessDenied)]
    [InlineData(2, PreflightFindings.ServerWritePathNotFound)]
    [InlineData(3, PreflightFindings.ServerWritePathNotFound)]
    [InlineData(53, PreflightFindings.ServerWriteNetworkPathUnreachable)]
    [InlineData(67, PreflightFindings.ServerWriteNetworkPathUnreachable)]
    [InlineData(1326, PreflightFindings.ServerWriteShareAuthenticationFailed)]
    [InlineData(112, PreflightFindings.ServerWriteDiskFull)]
    [InlineData(999, PreflightFindings.ServerWriteFailed)]
    public void ProbeFailuresAreClassifiedByOperatingSystemError(int osError, string expected)
    {
        SqlErrorInfo[] errors =
        [
            new(3013, "BACKUP DATABASE is terminating abnormally."),
            new(3201, $"Cannot open backup device 'x'. Operating system error {osError}(text)."),
        ];

        Assert.Equal(expected, SqlServerPreflight.ClassifyProbeFailure(errors, out var parsed));
        Assert.Equal(osError, parsed);
        Assert.Equal(3201, SqlErrors.PrimaryDeviceError(errors).Number);
    }

    [Fact]
    public void ProbeFailureWithoutDeviceErrorIsGeneric()
    {
        Assert.Equal(
            PreflightFindings.ServerWriteFailed,
            SqlServerPreflight.ClassifyProbeFailure([new SqlErrorInfo(3013, "terminating")], out var osError));
        Assert.Equal(0, osError);
        Assert.Equal(0, SqlErrors.PrimaryDeviceError([]).Number);
    }

    [Theory]
    [InlineData(262, true)]
    [InlineData(229, true)]
    [InlineData(300, true)]
    [InlineData(916, true)]
    [InlineData(911, true)]
    [InlineData(3201, false)]
    public void PermissionErrorsAreRecognized(int number, bool expected)
        => Assert.Equal(expected, SqlErrors.IsPermissionError([new SqlErrorInfo(3013, ""), new SqlErrorInfo(number, "")]));
}
