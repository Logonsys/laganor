using System.Text.Json;
using Laganor.Core;
using Laganor.Core.Secrets.External;
using Laganor.Core.Storage;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.Json;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Laganor.Persistence.Targets;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Transfer;

public interface IConfigurationTransfer
{
    Task<ConfigurationDocument> ExportAsync(CancellationToken cancellationToken = default);

    Task ExportAsync(Stream destination, CancellationToken cancellationToken = default);

    Task<ConfigurationImportResult> ImportAsync(ConfigurationDocument document, CancellationToken cancellationToken = default);

    Task<ConfigurationImportResult> ImportAsync(Stream source, CancellationToken cancellationToken = default);

    Task<bool> IsEmptyAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlySet<string>> ImportedSecretNamesAsync(CancellationToken cancellationToken = default);
}

public sealed class ConfigurationTransfer : IConfigurationTransfer
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly DatabaseOptionsMonitor _options;
    private readonly TimeProvider _time;
    private readonly IStorageProviderRegistry _providers;
    private readonly Core.Notifications.INotificationProviderRegistry _notifications;
    private readonly Core.Secrets.ISecretStore _secrets;
    private readonly ISecretSourceProviderRegistry _secretProviders;
    private readonly Secrets.ISecretSourceRepository _secretSources;

    public ConfigurationTransfer(
        IDbContextFactory<LaganorDbContext> contexts,
        DatabaseOptionsMonitor options,
        TimeProvider time,
        IStorageProviderRegistry providers,
        Core.Notifications.INotificationProviderRegistry notifications,
        Core.Secrets.ISecretStore secrets,
        ISecretSourceProviderRegistry secretProviders,
        Secrets.ISecretSourceRepository secretSources)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(secretProviders);
        ArgumentNullException.ThrowIfNull(secretSources);
        _notifications = notifications;
        _secrets = secrets;
        _secretProviders = secretProviders;
        _secretSources = secretSources;
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(providers);

        _contexts = contexts;
        _options = options;
        _time = time;
        _providers = providers;
    }

    public Task<ConfigurationDocument> ExportAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var profiles = await db.ServerProfiles.AsNoTracking()
                    .OrderBy(p => p.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var rows = await db.Settings.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
                var targets = await db.StorageTargets.AsNoTracking()
                    .OrderBy(t => t.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var channels = await db.NotificationChannels.AsNoTracking()
                    .OrderBy(c => c.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var jobs = (await db.BackupJobs.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
                    .ToLookup(j => j.SourceId, StringComparer.Ordinal);
                var secretSources = await db.SecretSources.AsNoTracking().OrderBy(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                var secretReferences = await db.SecretReferences.AsNoTracking().OrderBy(r => r.SecretName).ToListAsync(cancellationToken).ConfigureAwait(false);
                var document = new ConfigurationDocument
                {
                    ExportedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow()),
                    ProductVersion = ProductInfo.Version,
                    Servers = [.. profiles.Select(p => ServerProfileDocument.From(ServerProfileMapping.ToProfile(p, jobs[p.Id])))],
                    StorageTargets = [.. targets.Select(t => StorageTargetDocument.From(StorageTargetMapping.ToTarget(t)))],
                    NotificationChannels = [.. channels.Select(c => NotificationChannelDocument.From(Notifications.NotificationChannelRepository.ToChannel(c)))],
                    SecretSources = [.. secretSources.Select(s => SecretSourceDocument.From(Secrets.SecretSourceRepository.ToSource(s)))],
                    SecretReferences =
                    [
                        .. secretReferences.Select(r => new SecretReferenceDocument { SecretName = r.SecretName, SourceId = r.SourceId, Path = r.Path, Field = r.Field }),
                    ],
                };
                foreach (var section in SettingsSections.All)
                {
                    var row = rows.FirstOrDefault(r => r.Section == section.Name);
                    var value = row is null ? section.DefaultValue() : section.ReadDocument(row.Document, row.SchemaVersion);
                    document.Settings[section.Name] = new SettingsSectionDocument
                    {
                        SchemaVersion = section.SchemaVersion,
                        Value = JsonSerializer.SerializeToElement(value, section.ValueType, PersistenceJson.Options),
                    };
                }

                document.SecretNames = SecretsWithAValue(document);
                return document;
            }
        });

    public async Task ExportAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var document = await ExportAsync(cancellationToken).ConfigureAwait(false);
        await JsonSerializer.SerializeAsync(destination, document, PersistenceJson.Indented, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationImportResult> ImportAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ConfigurationDocument? document;
        try
        {
            document = await JsonSerializer.DeserializeAsync<ConfigurationDocument>(source, PersistenceJson.Options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new PersistenceException(PersistenceErrors.ImportDocumentInvalid, "The configuration document is not valid JSON of the expected shape.", ex);
        }

        return await ImportAsync(document ?? throw InvalidDocument("The configuration document is empty."), cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationImportResult> ImportAsync(ConfigurationDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var (profiles, targets, channels, settings) = Prepare(document, _providers, _notifications);
        var (secretSources, secretReferences) = PrepareSecretSources(document, profiles, targets, channels);

        await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    if (!await IsEmptyAsync(db, cancellationToken).ConfigureAwait(false))
                    {
                        throw new PersistenceException(
                            PersistenceErrors.ImportTargetNotEmpty,
                            "A configuration can only be imported into an installation without server profiles, storage targets and notification channels; this one already has some.");
                    }

                    var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                    foreach (var profile in profiles)
                    {
                        var entity = new ServerProfileEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                        ServerProfileMapping.CopyTo(profile, entity);
                        db.ServerProfiles.Add(entity);
                        foreach (var job in profile.Jobs)
                        {
                            var jobEntity = new BackupJobEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                            Jobs.BackupJobMapping.CopyTo(profile.Id, job, jobEntity);
                            db.BackupJobs.Add(jobEntity);
                        }
                    }

                    foreach (var target in targets)
                    {
                        var entity = new StorageTargetEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                        StorageTargetMapping.CopyTo(target, entity);
                        db.StorageTargets.Add(entity);
                    }

                    foreach (var channel in channels)
                    {
                        var entity = new NotificationChannelEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                        Notifications.NotificationChannelRepository.CopyTo(channel, entity);
                        db.NotificationChannels.Add(entity);
                    }

                    var existing = await db.Settings.ToDictionaryAsync(s => s.Section, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
                    foreach (var (section, value) in settings)
                    {
                        if (existing.TryGetValue(section.Name, out var row))
                        {
                            row.SchemaVersion = section.SchemaVersion;
                            row.Document = section.WriteDocument(value);
                            row.UpdatedUtc = now;
                            row.Version++;
                        }
                        else
                        {
                            db.Settings.Add(new SettingEntity
                            {
                                Section = section.Name,
                                SchemaVersion = section.SchemaVersion,
                                Document = section.WriteDocument(value),
                                UpdatedUtc = now,
                                Version = 1,
                            });
                        }
                    }

                    db.SecretReferences.RemoveRange(await db.SecretReferences.ToListAsync(cancellationToken).ConfigureAwait(false));
                    db.SecretSources.RemoveRange(await db.SecretSources.ToListAsync(cancellationToken).ConfigureAwait(false));
                    foreach (var source in secretSources)
                    {
                        var entity = new SecretSourceEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                        Secrets.SecretSourceRepository.CopyTo(source, entity);
                        db.SecretSources.Add(entity);
                    }

                    foreach (var reference in secretReferences)
                    {
                        db.SecretReferences.Add(new SecretReferenceEntity
                        {
                            SecretName = reference.SecretName,
                            SourceId = reference.SourceId,
                            Path = reference.Path,
                            Field = reference.Field,
                            UpdatedUtc = now,
                            Version = 1,
                        });
                    }

                    db.ImportedSecrets.RemoveRange(await db.ImportedSecrets.ToListAsync(cancellationToken).ConfigureAwait(false));
                    foreach (var name in (document.SecretNames ?? []).Distinct(StringComparer.Ordinal))
                    {
                        db.ImportedSecrets.Add(new ImportedSecretEntity { SecretName = name, ImportedUtc = now });
                    }

                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }).ConfigureAwait(false);

        await _options.NotifyChangedAsync().ConfigureAwait(false);
        _secretSources.Reload();
        IReadOnlyList<OwnedSecret>? toEnter = null;
        if (document.SecretNames is { } held)
        {
            var names = held.ToHashSet(StringComparer.Ordinal);
            toEnter =
            [
                .. ConfigurationSecrets.References(profiles, targets, channels, _providers, _notifications, secretSources, _secretProviders, SsoOf(document))
                    .Where(r => names.Contains(r.SecretName)),
            ];
        }

        return new ConfigurationImportResult(profiles.Count, targets.Count, channels.Count, toEnter);
    }

    public Task<IReadOnlySet<string>> ImportedSecretNamesAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlySet<string>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var names = await db.ImportedSecrets.AsNoTracking().Select(s => s.SecretName).ToListAsync(cancellationToken).ConfigureAwait(false);
                return names.ToHashSet(StringComparer.Ordinal);
            }
        });

    public Task<bool> IsEmptyAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                return await IsEmptyAsync(db, cancellationToken).ConfigureAwait(false);
            }
        });

    private static async Task<bool> IsEmptyAsync(LaganorDbContext db, CancellationToken cancellationToken)
        => !(await db.ServerProfiles.AnyAsync(cancellationToken).ConfigureAwait(false)
             || await db.StorageTargets.AnyAsync(cancellationToken).ConfigureAwait(false)
             || await db.NotificationChannels.AnyAsync(cancellationToken).ConfigureAwait(false));

    private static Core.Configuration.SsoOptions? SsoOf(ConfigurationDocument document)
    {
        if (!document.Settings.TryGetValue(SettingsSections.Sso.Name, out var section))
        {
            return null;
        }

        try
        {
            return section.Value.Deserialize<Core.Configuration.SsoOptions>(PersistenceJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private List<string>? SecretsWithAValue(ConfigurationDocument document)
    {
        try
        {
            return
            [
                .. ConfigurationSecrets.References(
                        document.Servers.Select(s => s.ToProfile()),
                        document.StorageTargets.Select(t => t.ToTarget()),
                        document.NotificationChannels.Select(c => c.ToChannel()),
                        _providers,
                        _notifications,
                        (document.SecretSources ?? []).Select(s => s.ToSource()),
                        _secretProviders,
                        SsoOf(document))
                    .Select(r => r.SecretName)
                    .Distinct(StringComparer.Ordinal)
                    .Where(name => !(document.SecretReferences ?? []).Any(r => string.Equals(r.SecretName, name, StringComparison.Ordinal)))
                    .Where(_secrets.Exists)
                    .Order(StringComparer.Ordinal),
            ];
        }
        catch (Core.Secrets.SecretVaultException)
        {
            return null;
        }
    }

    private static (
        List<Core.Configuration.ServerProfile> Profiles,
        List<StorageTarget> Targets,
        List<Core.Notifications.NotificationChannel> Channels,
        List<(SettingsSection Section, object Value)> Settings) Prepare(
            ConfigurationDocument document,
            IStorageProviderRegistry providers,
            Core.Notifications.INotificationProviderRegistry notifications)
    {
        if (!string.Equals(document.Format, ConfigurationDocument.FormatName, StringComparison.Ordinal))
        {
            throw InvalidDocument($"The document is not a Laganor configuration export (format '{document.Format}').");
        }

        if (document.Version is < ConfigurationDocument.MinimumVersion or > ConfigurationDocument.CurrentVersion)
        {
            throw new PersistenceException(
                PersistenceErrors.ImportVersionUnsupported,
                $"Configuration document version {document.Version} is not supported; this version of Laganor reads versions {ConfigurationDocument.MinimumVersion} to {ConfigurationDocument.CurrentVersion}.");
        }

        var errors = new List<ValidationError>();
        var profiles = new List<Core.Configuration.ServerProfile>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (item, index) in (document.Servers ?? []).Select((s, i) => (s, i)))
        {
            if (item is null)
            {
                errors.Add(new ValidationError($"servers[{index}]", ValidationCodes.Required));
                continue;
            }

            var profile = item.ToProfile();
            errors.AddRange(ServerProfileValidator.Validate(profile).Select(e => e with { Field = $"servers[{index}].{e.Field}" }));
            if (!ids.Add(profile.Id))
            {
                errors.Add(new ValidationError($"servers[{index}].id", ValidationCodes.Duplicate));
            }

            if (!names.Add(ServerProfileMapping.NormalizeName(profile.DisplayName)))
            {
                errors.Add(new ValidationError($"servers[{index}].name", ValidationCodes.Duplicate));
            }

            profiles.Add(profile);
        }

        var targets = new List<StorageTarget>();
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        var targetNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (item, index) in (document.StorageTargets ?? []).Select((t, i) => (t, i)))
        {
            if (item is null)
            {
                errors.Add(new ValidationError($"storageTargets[{index}]", ValidationCodes.Required));
                continue;
            }

            var target = item.ToTarget();
            errors.AddRange(StorageTargetMapping.Validate(target, providers).Select(e => e with { Field = $"storageTargets[{index}].{e.Field}" }));
            if (!targetIds.Add(target.Id))
            {
                errors.Add(new ValidationError($"storageTargets[{index}].id", ValidationCodes.Duplicate));
            }

            if (!targetNames.Add(StorageTargetMapping.NormalizeName(target.DisplayName)))
            {
                errors.Add(new ValidationError($"storageTargets[{index}].name", ValidationCodes.Duplicate));
            }

            targets.Add(target);
        }

        var channels = new List<Core.Notifications.NotificationChannel>();
        var channelIds = new HashSet<string>(StringComparer.Ordinal);
        var channelNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (item, index) in (document.NotificationChannels ?? []).Select((c, i) => (c, i)))
        {
            if (item is null)
            {
                errors.Add(new ValidationError($"notificationChannels[{index}]", ValidationCodes.Required));
                continue;
            }

            var channel = item.ToChannel();
            errors.AddRange(notifications.Validate(channel).Select(d => new ValidationError($"notificationChannels[{index}].{d.Field ?? "channel"}", d.Code)));
            if (!channelIds.Add(channel.Id))
            {
                errors.Add(new ValidationError($"notificationChannels[{index}].id", ValidationCodes.Duplicate));
            }

            if (!channelNames.Add(StorageTargetMapping.NormalizeName(channel.DisplayName)))
            {
                errors.Add(new ValidationError($"notificationChannels[{index}].name", ValidationCodes.Duplicate));
            }

            if (channel.SourceIds is { } wanted && wanted.Any(id => !ids.Contains(id)))
            {
                errors.Add(new ValidationError($"notificationChannels[{index}].sourceIds", Core.Notifications.NotificationErrors.SourceUnknown));
            }

            channels.Add(channel);
        }

        var settings = new List<(SettingsSection, object)>();
        foreach (var (name, entry) in document.Settings ?? [])
        {
            if (document.Version < ConfigurationDocument.FirstVersionWithNotificationChannels
                && string.Equals(name, ConfigurationDocument.LegacyNotificationsSection, StringComparison.Ordinal))
            {
                continue;
            }

            var section = SettingsSections.Find(name)
                ?? throw InvalidDocument($"The document has an unknown settings section '{name}'.");
            if (entry is null || entry.SchemaVersion != section.SchemaVersion)
            {
                throw new PersistenceException(
                    PersistenceErrors.ImportVersionUnsupported,
                    $"The settings section '{name}' in the document uses schema version {entry?.SchemaVersion}; this version of Laganor reads version {section.SchemaVersion}.");
            }

            object value;
            try
            {
                value = entry.Value.Deserialize(section.ValueType, PersistenceJson.Options)
                    ?? throw InvalidDocument($"The settings section '{name}' is empty.");
            }
            catch (JsonException ex)
            {
                throw new PersistenceException(PersistenceErrors.ImportDocumentInvalid, $"The settings section '{name}' is not valid.", ex);
            }

            errors.AddRange(section.Validate(value));
            settings.Add((section, value));
        }

        var scheduleCron = settings.Select(s => s.Item2).OfType<Core.Configuration.ScheduleOptions>().FirstOrDefault()?.Cron;
        foreach (var (item, index) in (document.Servers ?? []).Select((s, i) => (s, i)))
        {
            var profile = item is null ? null : profiles.FirstOrDefault(p => string.Equals(p.Id, item.Id, StringComparison.Ordinal));
            if (profile is null)
            {
                continue;
            }

            if (document.Version < ConfigurationDocument.FirstVersionWithJobs && profile.Jobs.Count == 0)
            {
                profile.Jobs = [Core.Jobs.BackupJob.ImplicitFull(item!.Cron ?? scheduleCron)];
            }

            var jobIds = new HashSet<string>(StringComparer.Ordinal);
            var jobNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (job, jobIndex) in profile.Jobs.Select((j, i) => (j, i)))
            {
                var prefix = $"servers[{index}].jobs[{jobIndex}]";
                errors.AddRange(Jobs.BackupJobValidator.Validate(job).Select(e => e with { Field = $"{prefix}.{e.Field}" }));
                if (!jobIds.Add(job.Id))
                {
                    errors.Add(new ValidationError($"{prefix}.id", ValidationCodes.Duplicate));
                }

                if (!jobNames.Add(Jobs.BackupJobMapping.NormalizeName(job.DisplayName)))
                {
                    errors.Add(new ValidationError($"{prefix}.name", ValidationCodes.Duplicate));
                }
            }
        }

        foreach (var (name, index) in (document.SecretNames ?? []).Select((n, i) => (n, i)))
        {
            if (!Core.Secrets.SecretNames.IsValid(name))
            {
                errors.Add(new ValidationError($"secretNames[{index}]", ValidationCodes.InvalidFormat));
            }
        }

        Validation.ThrowIfAny(errors);
        return (profiles, targets, channels, settings);
    }

    private (List<SecretSource> Sources, List<ExternalSecretReference> References) PrepareSecretSources(
        ConfigurationDocument document,
        List<Core.Configuration.ServerProfile> profiles,
        List<StorageTarget> targets,
        List<Core.Notifications.NotificationChannel> channels)
    {
        var errors = new List<ValidationError>();
        var sources = new List<SecretSource>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (item, index) in (document.SecretSources ?? []).Select((s, i) => (s, i)))
        {
            if (item is null)
            {
                errors.Add(new ValidationError($"secretSources[{index}]", ValidationCodes.Required));
                continue;
            }

            var source = item.ToSource();
            errors.AddRange(_secretProviders.Validate(source).Select(d => new ValidationError($"secretSources[{index}].{d.Field ?? "source"}", d.Code)));
            if (!ids.Add(source.Id))
            {
                errors.Add(new ValidationError($"secretSources[{index}].id", ValidationCodes.Duplicate));
            }

            if (!names.Add(StorageTargetMapping.NormalizeName(source.DisplayName)))
            {
                errors.Add(new ValidationError($"secretSources[{index}].name", ValidationCodes.Duplicate));
            }

            sources.Add(source);
        }

        var owned = ConfigurationSecrets.References(profiles, targets, channels, _providers, _notifications)
            .Select(r => r.SecretName)
            .ToHashSet(StringComparer.Ordinal);
        var references = new List<ExternalSecretReference>();
        var secretNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (item, index) in (document.SecretReferences ?? []).Select((r, i) => (r, i)))
        {
            var prefix = $"secretReferences[{index}]";
            if (item is null)
            {
                errors.Add(new ValidationError(prefix, ValidationCodes.Required));
                continue;
            }

            if (!Core.Secrets.SecretNames.IsValid(item.SecretName) || !ExternalSecretNames.CanReference(item.SecretName) || !owned.Contains(item.SecretName))
            {
                errors.Add(new ValidationError(prefix + ".secretName", ValidationCodes.InvalidFormat));
            }
            else if (!secretNames.Add(item.SecretName))
            {
                errors.Add(new ValidationError(prefix + ".secretName", ValidationCodes.Duplicate));
            }

            var source = sources.FirstOrDefault(s => string.Equals(s.Id, item.SourceId, StringComparison.Ordinal));
            if (source is null)
            {
                errors.Add(new ValidationError(prefix + ".sourceId", SecretSourceErrors.SourceUnknown));
            }
            else if (!ExternalSecretReference.IsValidPath(item.Path)
                     || (_secretProviders.TryResolve(source.Kind, out var provider) && provider.ValidatePath(item.Path) is not null))
            {
                errors.Add(new ValidationError(prefix + ".path", SecretSourceErrors.PathInvalid));
            }

            if (!ExternalSecretReference.IsValidField(item.Field))
            {
                errors.Add(new ValidationError(prefix + ".field", ValidationCodes.InvalidFormat));
            }

            references.Add(new ExternalSecretReference(item.SecretName ?? "", item.SourceId ?? "", item.Path ?? "", item.Field));
        }

        Validation.ThrowIfAny(errors);
        return (sources, references);
    }

    private static PersistenceException InvalidDocument(string message)
        => new(PersistenceErrors.ImportDocumentInvalid, message);
}
