using System.Reflection;
using Laganor.Core.Diagnostics;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Restore;
using Xunit;

namespace Laganor.Core.Tests.Diagnostics;

public sealed class DiagnosticCodeTests
{
    public static TheoryData<Type> CoreCodeTypes() =>
    [
        typeof(PreflightCheckKinds),
        typeof(PreflightFindings),
        typeof(EngineErrorCodes),
        typeof(RestoreFailures),
        typeof(RestoreCodes),
    ];

    [Theory]
    [MemberData(nameof(CoreCodeTypes))]
    public void CoreCodesAreUniqueValidAndInTheCoreNamespace(Type type)
    {
        var codes = type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.NotEmpty(codes);
        Assert.Equal(codes.Count, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code =>
        {
            Assert.True(DiagnosticCode.IsValid(code), code);
            Assert.Equal(DiagnosticCode.CoreNamespace, DiagnosticCode.NamespaceOf(code));
        });
    }

    [Theory]
    [InlineData("core.connected", true)]
    [InlineData("postgresql.wal-archive-missing", true)]
    [InlineData("sqlserver.write.access-denied", true)]
    [InlineData("core", false)]
    [InlineData(".connected", false)]
    [InlineData("core.", false)]
    [InlineData("Core.connected", false)]
    [InlineData("core.Connected", false)]
    [InlineData("core..connected", false)]
    [InlineData("core.-x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void CodesAreNamespacedKebabCase(string? code, bool expected)
        => Assert.Equal(expected, DiagnosticCode.IsValid(code));

    [Fact]
    public void CreateBuildsAndValidatesCodes()
    {
        Assert.Equal("mysql.binlog-disabled", DiagnosticCode.Create("mysql", "binlog-disabled"));
        Assert.Equal("mysql", DiagnosticCode.NamespaceOf("mysql.binlog-disabled"));
        Assert.Throws<ArgumentException>(() => DiagnosticCode.Create("MySql", "x"));
        Assert.Throws<ArgumentException>(() => DiagnosticCode.NamespaceOf("nonsense"));
    }
}
