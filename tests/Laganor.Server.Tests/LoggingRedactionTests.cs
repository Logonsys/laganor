using Laganor.Platform.Hosting;
using Laganor.Server.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Laganor.Server.Tests;

public sealed partial class LoggingRedactionTests
{
    private const string Slashes = "/" + "/";
    private const string Password = "Sup3r-S3cret-Passw0rd";
    private const string Passphrase = "correct horse battery staple again";
    private const string ApiToken = "lgn_AAAAbbbbCCCCddddEEEEffffGGGGhhhhIIIIjjjjKKK";
    private const string SetupToken = "lgs_ZZZZyyyyXXXXwwwwVVVVuuuuTTTTssssRRRRqqqqPPP";
    private const string VaultKey = "q2Jb0nU1vYc8lRk4Hs7Wd3Pa6Eg9Tz5Xm1Lo0Ki2Nj8=";
    private const string BearerValue = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.c2lnbmF0dXJl";

    private static readonly string[] _secrets = [Password, Passphrase, ApiToken, SetupToken, VaultKey, BearerValue, "hunter2hunter2", "PrivKeyBody0123456789"];

    [Fact]
    public void SecretsInTypicalLogCallsAndExceptionsNeverReachTheSinks()
    {
        using var home = new TempHome();
        var memory = new MemorySink();
        var directory = Path.Combine(home.Path, "logs");
        Directory.CreateDirectory(directory);
        var pipeline = new LogPipeline(new LoggingSettings { ConsoleFormat = ConsoleLogFormat.Off }, HostRunMode.Console, [memory]);
        pipeline.File.Activate(directory);
        using (var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(pipeline.CreateProvider())))
        {
            var logger = factory.CreateLogger("Laganor.Tests.Redaction");
            LogConnection(logger, $"Server=db;User Id=sa;Password={Password};Encrypt=true");
            LogPassword(logger, Password);
            LogPassphrase(logger, Passphrase);
            LogToken(logger, ApiToken);
            LogKey(logger, VaultKey);
            LogValue(logger, $"setup token {SetupToken} was issued");
            LogValue(logger, $"Authorization: Bearer {BearerValue}");
            LogValue(logger, "{\"userName\":\"a\",\"password\":\"hunter2hunter2\"}");
            LogValue(logger, $"sftp:{Slashes}backup:{Password}@files.example/path");
            LogValue(logger, "-----BEGIN PRIVATE KEY-----\nPrivKeyBody0123456789\n-----END PRIVATE KEY-----");
            var settings = new { Host = "db", Password, ApiKey = VaultKey };
            LogStructure(logger, settings);
            LogFailure(logger, new InvalidOperationException($"Login failed; connection string was Data Source=x;Password={Password}", new IOException($"token={ApiToken}")));
            LogInterpolated(logger);
        }

        pipeline.Dispose();
        var everything = memory.Everything() + string.Concat(Directory.GetFiles(directory).Select(File.ReadAllText));

        Assert.NotEmpty(memory.Events);
        Assert.NotEmpty(Directory.GetFiles(directory));
        foreach (var secret in _secrets)
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }

        Assert.Contains(LogRedactor.Mask, everything, StringComparison.Ordinal);
        Assert.Contains("Host", everything, StringComparison.Ordinal);
        Assert.Contains("files.example", everything, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", everything, StringComparison.Ordinal);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2254:Template should be a static expression", Justification = "The test proves that an interpolated message, which bypasses structured properties, is still redacted.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "An ad-hoc logger call is the case under test.")]
    private static void LogInterpolated(ILogger logger)
        => logger.LogWarning($"Interpolated pwd={Password} and passphrase: {Passphrase}");

    [Theory]
    [InlineData("Password=abc;", "Password=[redacted];")]
    [InlineData("pwd = 'abc'", "pwd = '[redacted]'")]
    [InlineData("\"clientSecret\": \"abc\"", "\"clientSecret\": \"[redacted]\"")]
    [InlineData("Bearer abc.def", "Bearer [redacted]")]
    [InlineData("https:" + Slashes + "u:p@host/x", "https:" + Slashes + "u:[redacted]@host/x")]
    [InlineData("vault key id 0123456789abcdef", "vault key id 0123456789abcdef")]
    [InlineData("at Laganor.Server.Api.SessionAndTokenEndpoints.cs:line 42", "at Laganor.Server.Api.SessionAndTokenEndpoints.cs:line 42")]
    public void TheRedactorMasksValuesButKeepsStructure(string input, string expected)
        => Assert.Equal(expected, LogRedactor.Redact(input));

    [Fact]
    public void TheSystemdFormatWritesOnePrefixedLinePerEvent()
    {
        var parser = new Serilog.Parsing.MessageTemplateParser();
        var logEvent = new Serilog.Events.LogEvent(
            DateTimeOffset.UtcNow,
            Serilog.Events.LogEventLevel.Warning,
            new InvalidOperationException("first line" + Environment.NewLine + "second line"),
            parser.Parse("Backup of {Server} failed"),
            [
                new Serilog.Events.LogEventProperty("Server", new Serilog.Events.ScalarValue("erp")),
                new Serilog.Events.LogEventProperty("SourceContext", new Serilog.Events.ScalarValue("Laganor.Test")),
            ]);
        using var writer = new StringWriter();

        new SystemdTextFormatter().Format(logEvent, writer);

        var line = writer.ToString();
        Assert.StartsWith("<4>Laganor.Test: Backup of \"erp\" failed | System.InvalidOperationException: first line | second line", line, StringComparison.Ordinal);
        Assert.Equal(1, line.Count(c => c == '\n'));
    }

    [Theory]
    [InlineData(ConsoleLogFormat.Auto, HostRunMode.Console, ConsoleLogFormat.Text)]
    [InlineData(ConsoleLogFormat.Auto, HostRunMode.Systemd, ConsoleLogFormat.Systemd)]
    [InlineData(ConsoleLogFormat.Auto, HostRunMode.WindowsService, ConsoleLogFormat.Off)]
    [InlineData(ConsoleLogFormat.Json, HostRunMode.Systemd, ConsoleLogFormat.Json)]
    public void TheConsoleFormatFollowsTheRunModeUnlessConfigured(ConsoleLogFormat configured, HostRunMode mode, ConsoleLogFormat expected)
        => Assert.Equal(expected, LogPipeline.ResolveConsoleFormat(configured, mode));

    [Theory]
    [InlineData("Password", true)]
    [InlineData("ConnectionString", true)]
    [InlineData("VaultKey", true)]
    [InlineData("api_token", true)]
    [InlineData("KeyId", false)]
    [InlineData("ServerId", false)]
    [InlineData("Fingerprint", false)]
    public void SensitivePropertyNamesAreRecognised(string name, bool expected)
        => Assert.Equal(expected, LogRedactor.IsSensitiveName(name));

    [LoggerMessage(Level = LogLevel.Information, Message = "Connecting with {ConnectionString}")]
    private static partial void LogConnection(ILogger logger, string connectionString);

    [LoggerMessage(Level = LogLevel.Information, Message = "User password {Password}")]
    private static partial void LogPassword(ILogger logger, string password);

    [LoggerMessage(Level = LogLevel.Information, Message = "Escrow passphrase {Passphrase}")]
    private static partial void LogPassphrase(ILogger logger, string passphrase);

    [LoggerMessage(Level = LogLevel.Information, Message = "Issued {Token}")]
    private static partial void LogToken(ILogger logger, string token);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Vault key {Key}")]
    private static partial void LogKey(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Value {Value}")]
    private static partial void LogValue(ILogger logger, string value);

    [LoggerMessage(Level = LogLevel.Information, Message = "Settings {@Settings}")]
    private static partial void LogStructure(ILogger logger, object settings);

    [LoggerMessage(Level = LogLevel.Error, Message = "The operation failed.")]
    private static partial void LogFailure(ILogger logger, Exception exception);
}
