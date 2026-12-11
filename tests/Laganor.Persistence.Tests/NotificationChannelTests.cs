using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Notifications;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Notifications;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Transfer;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Persistence.Tests;

internal sealed class FakeNotificationProvider : INotificationProvider
{
    public const string ProviderKind = "fake";
    public const string RoomSetting = "room";
    public const string UrlSecret = "url";
    public const string TokenSecret = "token";

    public string Kind => ProviderKind;

    public NotificationProviderDescription Description { get; } = new()
    {
        Fields =
        [
            new NotificationField(RoomSetting, NotificationFieldKind.Text) { Required = true },
            new NotificationField(UrlSecret, NotificationFieldKind.Secret) { Required = true },
            new NotificationField(TokenSecret, NotificationFieldKind.Secret),
        ],
    };

    public IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel)
        => string.IsNullOrWhiteSpace(channel.GetString(RoomSetting)) ? [new NotificationDiagnostic(NotificationErrors.SettingRequired, RoomSetting)] : [];

    public NotificationDiagnostic? ValidateSecret(NotificationChannel channel, string name, string value)
        => name == UrlSecret && !value.StartsWith("https:", StringComparison.Ordinal) ? new NotificationDiagnostic(NotificationErrors.InsecureAddress, name) : null;

    public Task SendAsync(NotificationChannel channel, NotificationMessage message, INotificationSecretSource secrets, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

public sealed class NotificationChannelTests
{
    private const string Address = "https:" + "/" + "/hooks.example.com/T0/B0/hook-secret-for-tests";
    private static readonly Dictionary<string, string> _address = new() { [FakeNotificationProvider.UrlSecret] = Address };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NotificationChannel Channel(string id, string? name = null) => new()
    {
        Id = id,
        Name = name ?? $"Channel {id}",
        Kind = FakeNotificationProvider.ProviderKind,
        Settings = new JsonObject { [FakeNotificationProvider.RoomSetting] = "backups" },
        Language = "tr",
        Events = [NotificationEventKinds.BackupFailed, NotificationEventKinds.RestoreFailed],
        SourceIds = ["erp", "crm"],
    };

    private static NotificationDelivery Delivery(string channel, string outcome, DateTimeOffset at, string? code = null, string? detail = null) => new()
    {
        ChannelId = channel,
        ChannelName = "Channel " + channel,
        ChannelKind = FakeNotificationProvider.ProviderKind,
        EventKind = NotificationEventKinds.BackupFailed,
        SourceId = "erp",
        Outcome = outcome,
        ErrorCode = code,
        Detail = detail,
        Attempts = outcome == NotificationDeliveryOutcomes.Delivered ? 1 : 3,
        OccurredUtc = at,
        FinishedUtc = at.AddSeconds(2),
    };

    [Fact]
    public async Task AChannelRoundTripsWithEveryFieldAndIsTheStoreTheDispatcherReads()
    {
        await using var database = await TestDatabase.CreateAsync();

        var created = await database.Channels.CreateAsync(Channel("ops", "  Operations  "), _address, "alice", Ct);
        var loaded = (await database.Channels.GetStoredAsync("ops", Ct))!;
        var listed = Assert.Single(await database.Channels.ListAsync(Ct));

        Assert.Equal((1, TestDatabase.Start), (created.Version, created.CreatedUtc));
        Assert.Equal("Operations", loaded.Channel.Name);
        Assert.Equal("backups", loaded.Channel.GetString(FakeNotificationProvider.RoomSetting));
        Assert.Equal("tr", loaded.Channel.Language);
        Assert.True(loaded.Channel.Enabled);
        Assert.Equal([NotificationEventKinds.BackupFailed, NotificationEventKinds.RestoreFailed], listed.Events);
        Assert.Equal(["erp", "crm"], listed.SourceIds);
        Assert.Same(database.Channels, database.Provider.GetRequiredService<INotificationChannelStore>());
    }

    [Fact]
    public async Task SecretsLiveOnlyInTheVaultUnderThePerChannelNameAndGoWithTheChannel()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await database.Channels.CreateAsync(Channel("ops"), _address, "alice", Ct);
        var withToken = await database.Channels.UpdateAsync(
            created.Channel,
            created.Version,
            new Dictionary<string, string> { [FakeNotificationProvider.TokenSecret] = "token-for-tests" },
            "bob",
            Ct);

        var rows = database.Scalar("SELECT COUNT(*) FROM notification_channels WHERE settings LIKE '%hook-secret%' OR settings LIKE '%token-for-tests%' OR name LIKE '%hook-secret%'");
        var audit = (await database.Audit.QueryAsync(new AuditQuery { ActionPrefix = "notification-channel." }, Ct)).Items;

        Assert.Equal(Address, database.Secrets.GetString("notify-ops-url"));
        Assert.Equal("token-for-tests", database.Secrets.GetString("notify-ops-token"));
        Assert.Equal(["url", "token"], database.Channels.StoredSecrets(withToken.Channel));
        Assert.Equal(0, rows);
        Assert.Contains("\"secretsChanged\":\"token\"", audit[0].Detail, StringComparison.Ordinal);
        Assert.All(audit, a => Assert.DoesNotContain("hook-secret", a.Detail, StringComparison.Ordinal));
        Assert.All(audit, a => Assert.DoesNotContain("token-for-tests", a.Detail, StringComparison.Ordinal));

        await database.Channels.DeleteAsync("ops", withToken.Version, "carol", Ct);

        Assert.False(database.Secrets.Exists("notify-ops-url"));
        Assert.False(database.Secrets.Exists("notify-ops-token"));
        Assert.Empty(await database.Channels.ListAsync(Ct));
    }

    [Fact]
    public async Task InvalidChannelsAndSecretsAreRefusedWithFieldCodesAndStoreNothing()
    {
        await using var database = await TestDatabase.CreateAsync();
        var bad = Channel("Not An Id", " ");
        bad.Language = "de";
        bad.Events = ["backup.imagined"];
        bad.SourceIds = [];
        bad.Settings = new JsonObject { ["colour"] = "red", [FakeNotificationProvider.UrlSecret] = Address };
        var unknownKind = Channel("other");
        unknownKind.Kind = "pager";

        var invalid = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Channels.CreateAsync(bad, _address, cancellationToken: Ct));
        var kind = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Channels.CreateAsync(unknownKind, cancellationToken: Ct));
        var missing = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Channels.CreateAsync(Channel("ops"), cancellationToken: Ct));
        var secrets = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Channels.CreateAsync(
            Channel("ops"),
            new Dictionary<string, string> { [FakeNotificationProvider.UrlSecret] = "http:" + "/" + "/hooks.example.com/x", [FakeNotificationProvider.TokenSecret] = "", ["other"] = "x" },
            cancellationToken: Ct));

        Assert.Equal(
            [
                new ValidationError("id", NotificationErrors.SettingInvalid),
                new ValidationError("name", NotificationErrors.SettingRequired),
                new ValidationError("language", NotificationErrors.LanguageUnknown),
                new ValidationError("events", NotificationErrors.EventUnknown),
                new ValidationError("sourceIds", NotificationErrors.SettingRequired),
                new ValidationError("settings.colour", NotificationErrors.SettingInvalid),
                new ValidationError("settings.url", NotificationErrors.SecretValueNotAllowed),
                new ValidationError("settings.room", NotificationErrors.SettingRequired),
            ],
            invalid.Errors);
        Assert.Equal(new ValidationError("kind", NotificationErrors.UnknownKind), Assert.Single(kind.Errors));
        Assert.Equal(new ValidationError("secrets.url", NotificationErrors.SettingRequired), Assert.Single(missing.Errors));
        Assert.Equal(
            [
                new ValidationError("secrets.url", NotificationErrors.InsecureAddress),
                new ValidationError("secrets.token", NotificationErrors.SettingRequired),
                new ValidationError("secrets.other", NotificationErrors.SettingInvalid),
            ],
            secrets.Errors);
        Assert.Empty(await database.Channels.ListAsync(Ct));
        Assert.False(database.Secrets.Exists("notify-ops-url"));
    }

    [Fact]
    public async Task UpdatesUseOptimisticConcurrencyNamesAreUniqueAndTheKindCannotChange()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await database.Channels.CreateAsync(Channel("ops", "Operations"), _address, cancellationToken: Ct);
        await database.Channels.CreateAsync(Channel("dba", "Database team"), _address, cancellationToken: Ct);
        var changed = created.Channel.Clone();
        changed.Name = "On call";

        var updated = await database.Channels.UpdateAsync(changed, created.Version, cancellationToken: Ct);
        var conflict = await Assert.ThrowsAsync<PersistenceException>(() => database.Channels.UpdateAsync(changed, created.Version, cancellationToken: Ct));
        var sameId = await Assert.ThrowsAsync<PersistenceException>(() => database.Channels.CreateAsync(Channel("ops", "Another"), _address, cancellationToken: Ct));
        var sameName = await Assert.ThrowsAsync<PersistenceException>(() => database.Channels.CreateAsync(Channel("third", "database TEAM"), _address, cancellationToken: Ct));
        var missing = await Assert.ThrowsAsync<PersistenceException>(() => database.Channels.DeleteAsync("nobody", 1, cancellationToken: Ct));
        changed.Kind = "other";
        var kind = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Channels.UpdateAsync(changed, updated.Version, cancellationToken: Ct));

        Assert.Equal(2, updated.Version);
        Assert.Equal(PersistenceErrors.ConcurrencyConflict, conflict.Code);
        Assert.Equal(PersistenceErrors.AlreadyExists, sameId.Code);
        Assert.Equal(PersistenceErrors.DuplicateName, sameName.Code);
        Assert.Equal(PersistenceErrors.NotFound, missing.Code);
        Assert.NotEmpty(kind.Errors);
        Assert.False(database.Secrets.Exists("notify-third-url"));
    }

    [Fact]
    public async Task EveryChangeIsAudited()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await database.Channels.CreateAsync(Channel("ops"), _address, "alice", Ct);
        var disabled = await database.Channels.SetEnabledAsync("ops", false, created.Version, "bob", Ct);
        var changed = disabled.Channel.Clone();
        changed.Enabled = true;
        changed.Name = "New name";
        var updated = await database.Channels.UpdateAsync(changed, disabled.Version, actorName: "carol", cancellationToken: Ct);
        await database.Channels.DeleteAsync("ops", updated.Version, "dave", Ct);

        var records = (await database.Audit.QueryAsync(new AuditQuery { ActionPrefix = "notification-channel." }, Ct)).Items.Reverse().ToList();

        Assert.Equal(
            [
                (AuditActions.NotificationChannelCreated, "alice"),
                (AuditActions.NotificationChannelDisabled, "bob"),
                (AuditActions.NotificationChannelUpdated, "carol"),
                (AuditActions.NotificationChannelEnabled, "carol"),
                (AuditActions.NotificationChannelDeleted, "dave"),
            ],
            records.Select(r => (r.Action, r.Actor.Name)));
        Assert.All(records, r => Assert.Equal((AuditTargetTypes.NotificationChannel, "ops"), (r.TargetType, r.TargetId)));
        Assert.True((await database.Audit.VerifyAsync(Ct)).IsIntact);
    }

    [Fact]
    public async Task DeliveriesAreListedNewestFirstPerChannelWithTheLatestStateOfEach()
    {
        await using var database = await TestDatabase.CreateAsync();
        var at = TestDatabase.Start;
        await database.Deliveries.AppendAsync(Delivery("ops", NotificationDeliveryOutcomes.Delivered, at), Ct);
        await database.Deliveries.AppendAsync(Delivery("ops", NotificationDeliveryOutcomes.Failed, at.AddHours(1), NotificationErrors.Unreachable, new string('x', 400)), Ct);
        await database.Deliveries.AppendAsync(Delivery("dba", NotificationDeliveryOutcomes.Failed, at.AddHours(2), NotificationErrors.Rejected, "HTTP 500"), Ct);

        var all = await database.Deliveries.ListAsync(null, 0, 10, Ct);
        var ops = await database.Deliveries.ListAsync("ops", 0, 1, Ct);
        var states = await database.Deliveries.LatestPerChannelAsync(Ct);

        Assert.Equal(["dba", "ops", "ops"], all.Items.Select(d => d.ChannelId));
        Assert.Equal((2, 1), (ops.TotalCount, ops.Items.Count));
        var latest = ops.Items[0];
        Assert.Equal((NotificationDeliveryOutcomes.Failed, NotificationErrors.Unreachable, 3, "erp"), (latest.Outcome, latest.ErrorCode, latest.Attempts, latest.SourceId));
        Assert.Equal(NotificationDeliveryStore.MaxDetailLength, latest.Detail!.Length);
        Assert.Equal((at.AddHours(1), at.AddHours(1).AddSeconds(2)), (latest.OccurredUtc, latest.FinishedUtc));
        Assert.Equal(["dba", "ops"], states.Select(s => s.ChannelId));
        Assert.Equal((NotificationDeliveryOutcomes.Failed, (DateTimeOffset?)null), (states[0].Latest.Outcome, states[0].LastDeliveredUtc));
        Assert.Equal((NotificationDeliveryOutcomes.Failed, (DateTimeOffset?)at.AddSeconds(2)), (states[1].Latest.Outcome, states[1].LastDeliveredUtc));
    }

    [Fact]
    public async Task OnlyTheNewestDeliveriesOfAChannelAreKept()
    {
        await using var database = await TestDatabase.CreateAsync();
        for (var i = 0; i < NotificationDeliveryStore.KeepPerChannel + 5; i++)
        {
            await database.Deliveries.AppendAsync(Delivery("ops", NotificationDeliveryOutcomes.Delivered, TestDatabase.Start.AddMinutes(i)), Ct);
        }

        await database.Deliveries.AppendAsync(Delivery("dba", NotificationDeliveryOutcomes.Delivered, TestDatabase.Start), Ct);

        var ops = await database.Deliveries.ListAsync("ops", 0, 1, Ct);
        var oldest = await database.Deliveries.ListAsync("ops", NotificationDeliveryStore.KeepPerChannel - 1, 1, Ct);

        Assert.Equal(NotificationDeliveryStore.KeepPerChannel, ops.TotalCount);
        Assert.Equal(TestDatabase.Start.AddMinutes(NotificationDeliveryStore.KeepPerChannel + 4), ops.Items[0].OccurredUtc);
        Assert.Equal(TestDatabase.Start.AddMinutes(5), oldest.Items[0].OccurredUtc);
        Assert.Equal(1, (await database.Deliveries.ListAsync("dba", 0, 1, Ct)).TotalCount);
    }

    [Fact]
    public async Task ChannelsTravelInTheConfigurationExportWithoutTheirSecrets()
    {
        await using var source = await TestDatabase.CreateAsync();
        await using var target = await TestDatabase.CreateAsync();
        var channel = Channel("ops", "Operations");
        channel.SourceIds = null;
        await source.Channels.CreateAsync(channel, _address, cancellationToken: Ct);
        await source.Deliveries.AppendAsync(Delivery("ops", NotificationDeliveryOutcomes.Delivered, TestDatabase.Start), Ct);
        using var exported = new MemoryStream();

        await source.Transfer.ExportAsync(exported, Ct);
        var json = Encoding.UTF8.GetString(exported.ToArray());
        exported.Position = 0;
        await target.Transfer.ImportAsync(exported, Ct);

        using var document = JsonDocument.Parse(json);
        Assert.Equal("ops", document.RootElement.GetProperty("notificationChannels")[0].GetProperty("id").GetString());
        Assert.DoesNotContain("hook-secret", json, StringComparison.Ordinal);
        var imported = Assert.Single(await target.Channels.ListStoredAsync(Ct));
        Assert.Equal(("Operations", "tr", 1L), (imported.Channel.Name, imported.Channel.Language, imported.Version));
        Assert.Null(imported.Channel.SourceIds);
        Assert.Empty(target.Channels.StoredSecrets(imported.Channel));
        Assert.Equal(0, (await target.Deliveries.ListAsync(null, 0, 1, Ct)).TotalCount);
        var again = await Assert.ThrowsAsync<PersistenceException>(() => target.Transfer.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), Ct));
        Assert.Equal(PersistenceErrors.ImportTargetNotEmpty, again.Code);
    }

    [Fact]
    public async Task AnImportedChannelMustBeValidAndNameOnlySourcesOfTheSameDocument()
    {
        await using var database = await TestDatabase.CreateAsync();
        var document = new ConfigurationDocument { NotificationChannels = [NotificationChannelDocument.From(Channel("ops")), NotificationChannelDocument.From(Channel("ops", " "))] };

        var refused = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Transfer.ImportAsync(document, Ct));

        Assert.Equal(
            [
                new ValidationError("notificationChannels[0].sourceIds", NotificationErrors.SourceUnknown),
                new ValidationError("notificationChannels[1].name", NotificationErrors.SettingRequired),
                new ValidationError("notificationChannels[1].id", ValidationCodes.Duplicate),
                new ValidationError("notificationChannels[1].sourceIds", NotificationErrors.SourceUnknown),
            ],
            refused.Errors);
        Assert.Empty(await database.Channels.ListAsync(Ct));
    }

    [Fact]
    public async Task AnOlderExportWithTheFormerMailSettingsStillImportsAndLeavesNoChannel()
    {
        await using var database = await TestDatabase.CreateAsync();
        const string Older = """
            {"format":"laganor-configuration","version":3,"servers":[],"storageTargets":[],
             "settings":{"notifications":{"schemaVersion":1,"value":{"notifyOnSuccess":true,"smtp":{"host":"smtp.example","passwordSecretName":"smtp-password"}}},
                         "retention":{"schemaVersion":1,"value":{"localDays":1,"remoteDays":12,"keepLastPerDatabase":2}}}}
            """;

        await database.Transfer.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(Older)), Ct);

        Assert.Empty(await database.Channels.ListAsync(Ct));
        Assert.Equal(12, (await database.Settings.GetAsync(SettingsSections.Retention, Ct)).Value.RemoteDays);
        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM settings WHERE section = 'notifications'"));
    }

    [Fact]
    public async Task TheUpgradeDropsTheFormerMailSettingsRow()
    {
        await using var database = await TestDatabase.CreateAsync(initialize: false);
        Directory.CreateDirectory(database.Paths.PrivateDirectory);
        await File.WriteAllBytesAsync(database.DatabasePath, [], Ct);
        await using (var db = database.CreateContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261203203934_ArtifactHold", Ct);
        }

        database.Execute("INSERT INTO settings (section, schema_version, document, updated_utc, version) VALUES ('notifications', 1, '{}', 0, 1), ('history', 1, '{\"retentionDays\":30}', 0, 1)");

        await database.Initializer.InitializeAsync(Ct);

        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM settings WHERE section = 'notifications'"));
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM settings WHERE section = 'history'"));
        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM notification_channels"));
    }
}
