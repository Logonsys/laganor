using System.Globalization;
using System.Text.RegularExpressions;
using Laganor.Cli.Remote;
using Xunit;

namespace Laganor.Cli.Tests;

public sealed partial class CliCatalogTests
{
    [Fact]
    public void EveryApiOperationIsACommandOrIsCoveredByABuiltInCommand()
    {
        var described = OpenApiCatalog.Embedded.Operations.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var mapped = CliOperations.All.Select(o => o.OperationId).ToList();

        var missing = described.Except(mapped).Except(CliOperations.Implemented.Keys).Except(CliOperations.BrowserOnly).Order(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "API operations without a CLI command: " + string.Join(", ", missing));
        Assert.All(mapped.Concat(CliOperations.Implemented.Keys).Concat(CliOperations.BrowserOnly), id => Assert.Contains(id, described));
        Assert.Equal(mapped.Count, mapped.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(CliOperations.All.Count, CliOperations.All.Select(o => o.Command).Distinct(StringComparer.Ordinal).Count());
        Assert.All(CliOperations.All, o => Assert.NotNull(CliOperations.Group(o.Group)));
        Assert.All(CliOperations.Groups, g => Assert.Contains(CliOperations.All, o => o.Group == g.Name));
        Assert.All(CliOperations.All, o => Assert.Matches(Name(), o.Action));
    }

    [Fact]
    public void EveryCommandGroupAndOptionHasTextInBothLanguages()
    {
        var keys = CliOperations.All.Select(o => o.TextKey)
            .Concat(CliOperations.Groups.Select(g => g.TextKey))
            .Concat(OpenApiCatalog.Embedded.Operations.Where(o => !CliOperations.BrowserOnly.Contains(o.Id)).SelectMany(o => o.QueryParameters).Select(p => "Param." + p.Name).Distinct(StringComparer.Ordinal));
        var english = new Text(CultureInfo.GetCultureInfo("en"));
        var turkish = new Text(CultureInfo.GetCultureInfo("tr"));
        foreach (var key in keys)
        {
            var en = english[key];
            var tr = turkish[key];
            Assert.False(string.IsNullOrWhiteSpace(en), key);
            Assert.True(en != tr, $"{key} is not translated.");
            Assert.True(en.All(char.IsAscii), $"{key} has non-ASCII English text.");
        }
    }

    [Theory]
    [InlineData("password", true)]
    [InlineData("secrets.secret-access-key", true)]
    [InlineData("connection.password", true)]
    [InlineData("token", true)]
    [InlineData("recoveryCode", true)]
    [InlineData("passphrase", true)]
    [InlineData("name", false)]
    [InlineData("connection.port", false)]
    [InlineData("secretName", false)]
    [InlineData("userName", false)]
    public void SecretFieldsAreRecognisedWhereverTheyAreNested(string path, bool secret)
        => Assert.Equal(secret, ApiCommand.IsSecretPath(path));

    [GeneratedRegex("^[a-z]+(-[a-z]+)*$")]
    private static partial Regex Name();
}
