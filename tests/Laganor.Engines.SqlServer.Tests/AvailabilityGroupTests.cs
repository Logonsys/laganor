using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class AvailabilityGroupTests
{
    private static readonly DatabaseInfo _sales = new("Sales", 1024, IsOnline: true, IsSystem: false)
    {
        Ineligible = new Dictionary<BackupKind, string> { [BackupKind.Log] = SqlServerChainCodes.RecoveryModelSimple },
    };

    [Fact]
    public void ADatabaseOnTheNonPreferredReplicaIsSkippedWhileThePreferenceIsFollowed()
    {
        var skipped = SqlServerCatalog.ApplyAvailability(_sales, new AvailabilityReplica(IsPrimary: true, IsPreferred: false), followPreference: true);
        var kept = SqlServerCatalog.ApplyAvailability(_sales, new AvailabilityReplica(IsPrimary: true, IsPreferred: false), followPreference: false);
        var preferred = SqlServerCatalog.ApplyAvailability(_sales, new AvailabilityReplica(IsPrimary: false, IsPreferred: true), followPreference: true);

        Assert.Equal(SqlServerAvailabilityCodes.NotPreferredReplica, skipped.SkipCode);
        Assert.Null(kept.SkipCode);
        Assert.Null(preferred.SkipCode);
        Assert.Null(skipped.IneligibleReason(BackupKind.Differential));
    }

    [Fact]
    public void ASecondaryReplicaTakesNoDifferentialAndKeepsTheOtherReasons()
    {
        var secondary = SqlServerCatalog.ApplyAvailability(_sales, new AvailabilityReplica(IsPrimary: false, IsPreferred: true), followPreference: true);

        Assert.Equal(SqlServerAvailabilityCodes.SecondaryNoDifferential, secondary.IneligibleReason(BackupKind.Differential));
        Assert.Equal(SqlServerChainCodes.RecoveryModelSimple, secondary.IneligibleReason(BackupKind.Log));
        Assert.Null(secondary.IneligibleReason(BackupKind.Full));
    }

    [Fact]
    public void ThePreflightSaysWhereTheDatabasesOfTheGroupAreBackedUp()
    {
        var here = new Dictionary<string, AvailabilityReplica>(StringComparer.OrdinalIgnoreCase) { ["Sales"] = new(true, true) };
        var mixed = new Dictionary<string, AvailabilityReplica>(StringComparer.OrdinalIgnoreCase) { ["Sales"] = new(true, true), ["Billing"] = new(true, false), ["Archive"] = new(true, false) };

        Assert.Null(SqlServerPreflight.AvailabilityFinding(new Dictionary<string, AvailabilityReplica>(), followPreference: true));
        Assert.Equal((CheckStatus.Ok, SqlServerPreflightFindings.AvailabilityBackedUpHere), Pair(SqlServerPreflight.AvailabilityFinding(here, followPreference: true)));
        var elsewhere = SqlServerPreflight.AvailabilityFinding(mixed, followPreference: true)!.Value;
        Assert.Equal((CheckStatus.Ok, SqlServerPreflightFindings.AvailabilitySomeElsewhere), (elsewhere.Status, elsewhere.Finding));
        Assert.Equal(["Archive", "Billing"], elsewhere.Elsewhere);
        Assert.Equal((CheckStatus.Warning, SqlServerPreflightFindings.AvailabilityPreferenceIgnored), Pair(SqlServerPreflight.AvailabilityFinding(mixed, followPreference: false)));
    }

    private static (CheckStatus, string) Pair((CheckStatus Status, string Finding, IReadOnlyList<string> Elsewhere)? finding)
        => (finding!.Value.Status, finding.Value.Finding);
}
