using System.Text.RegularExpressions;
using Laganor.Server.Monitoring;
using Xunit;

namespace Laganor.Server.Tests;

public sealed partial class MonitoringDocumentTests
{
    [Fact]
    public async Task EveryMetricIsDocumentedAndTheDocumentAndTheDashboardNameOnlyMetricsThatExist()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Laganor.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            Assert.Skip("The repository root is not above the test assembly.");
            return;
        }

        await using var world = await JobWorld.CreateAsync();
        var families = await world.Factory.Service<MetricsCollector>().CollectAsync(TestContext.Current.CancellationToken);
        var names = families.Select(f => f.Name).ToList();
        var document = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "docs", "monitoring.md"), TestContext.Current.CancellationToken);
        var dashboard = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "docs", "reference", "grafana", "laganor-dashboard.json"), TestContext.Current.CancellationToken);
        var table = TableRow().Matches(document).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(names.Distinct(StringComparer.Ordinal).Count(), names.Count);
        Assert.Equal(names.Order(StringComparer.Ordinal), table.Order(StringComparer.Ordinal));
        Assert.All(MetricName().Matches(document).Select(m => m.Value).Distinct(), name => Assert.Contains(name, names));
        var used = MetricName().Matches(dashboard).Select(m => m.Value).Distinct().ToList();
        Assert.NotEmpty(used);
        Assert.All(used, name => Assert.Contains(name, names));
        Assert.All(families, family => Assert.Matches("^laganor_[a-z0-9_]+$", family.Name));
    }

    [GeneratedRegex(@"^\| `(laganor_[a-z0-9_]+)` \|", RegexOptions.Multiline)]
    private static partial Regex TableRow();

    [GeneratedRegex(@"laganor_[a-z0-9_]+(?<!_)\b(?![-.])")]
    private static partial Regex MetricName();
}
