using System.Diagnostics.CodeAnalysis;
using Laganor.Core.Configuration;

namespace Laganor.Core.Notifications;

public sealed class NotificationProviderRegistry : INotificationProviderRegistry
{
    public const int MaxSources = 500;

    private readonly Dictionary<string, INotificationProvider> _byKind = new(StringComparer.Ordinal);

    public NotificationProviderRegistry(IEnumerable<INotificationProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var provider in providers)
        {
            if (!_byKind.TryAdd(provider.Kind, provider))
            {
                throw new ArgumentException($"Notification provider '{provider.Kind}' is registered more than once.", nameof(providers));
            }
        }

        Providers = [.. _byKind.Values.OrderBy(p => p.Description.DisplayOrder).ThenBy(p => p.Kind, StringComparer.Ordinal)];
    }

    public IReadOnlyList<INotificationProvider> Providers { get; }

    public bool TryResolve(string kind, [NotNullWhen(true)] out INotificationProvider? provider)
    {
        provider = null;
        return kind is not null && _byKind.TryGetValue(kind, out provider);
    }

    public IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var problems = new List<NotificationDiagnostic>();
        if (!NotificationChannel.IsValidId(channel.Id))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, "id"));
        }

        if (string.IsNullOrWhiteSpace(channel.Name))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingRequired, "name"));
        }
        else if (channel.Name.Trim().Length > NotificationChannel.MaxNameLength || channel.Name.Any(char.IsControl))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, "name"));
        }

        if (!NotificationChannel.Languages.Contains(channel.Language, StringComparer.Ordinal))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.LanguageUnknown, "language"));
        }

        if (channel.Events.Count == 0)
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingRequired, "events"));
        }
        else if (channel.Events.Any(e => !NotificationEventKinds.Subscribable.Contains(e, StringComparer.Ordinal))
                 || channel.Events.Distinct(StringComparer.Ordinal).Count() != channel.Events.Count)
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.EventUnknown, "events"));
        }

        if (channel.SourceIds is { } sources
            && (sources.Count == 0
                || sources.Count > MaxSources
                || sources.Any(s => !ServerProfile.IsValidId(s))
                || sources.Distinct(StringComparer.Ordinal).Count() != sources.Count))
        {
            problems.Add(new NotificationDiagnostic(sources.Count == 0 ? NotificationErrors.SettingRequired : NotificationErrors.SettingInvalid, "sourceIds"));
        }

        if (!TryResolve(channel.Kind, out var provider))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.UnknownKind, "kind"));
            return problems;
        }

        var fields = provider.Description.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var (name, _) in channel.Settings)
        {
            if (!fields.TryGetValue(name, out var field))
            {
                problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, "settings." + name));
            }
            else if (field.IsSecret)
            {
                problems.Add(new NotificationDiagnostic(NotificationErrors.SecretValueNotAllowed, "settings." + name));
            }
        }

        problems.AddRange(provider.Validate(channel).Select(d => d with { Field = d.Field is null ? null : "settings." + d.Field }));
        return problems;
    }
}
