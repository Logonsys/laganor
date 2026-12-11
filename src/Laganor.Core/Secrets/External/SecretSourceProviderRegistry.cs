using System.Diagnostics.CodeAnalysis;
using Laganor.Core.Storage;

namespace Laganor.Core.Secrets.External;

public interface ISecretSourceProviderRegistry
{
    IReadOnlyList<ISecretSourceProvider> Providers { get; }

    bool TryResolve(string? kind, [NotNullWhen(true)] out ISecretSourceProvider? provider);

    IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source);
}

public sealed class SecretSourceProviderRegistry : ISecretSourceProviderRegistry
{
    private readonly Dictionary<string, ISecretSourceProvider> _byKind = new(StringComparer.Ordinal);

    public SecretSourceProviderRegistry(IEnumerable<ISecretSourceProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var provider in providers)
        {
            if (!StorageProviderRegistry.IsValidKind(provider.Kind) || provider.Kind.Length > SecretSource.MaxKindLength)
            {
                throw new ArgumentException($"'{provider.Kind}' is not a valid secret source kind.", nameof(providers));
            }

            if (!_byKind.TryAdd(provider.Kind, provider))
            {
                throw new ArgumentException($"Secret source provider '{provider.Kind}' is registered more than once.", nameof(providers));
            }
        }

        Providers = [.. _byKind.Values.OrderBy(p => p.Description.DisplayOrder).ThenBy(p => p.Kind, StringComparer.Ordinal)];
    }

    public IReadOnlyList<ISecretSourceProvider> Providers { get; }

    public bool TryResolve(string? kind, [NotNullWhen(true)] out ISecretSourceProvider? provider)
    {
        provider = null;
        return kind is not null && _byKind.TryGetValue(kind, out provider);
    }

    public IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var problems = new List<SecretSourceDiagnostic>();
        if (!SecretSource.IsValidId(source.Id))
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "id"));
        }

        if (string.IsNullOrWhiteSpace(source.Name))
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingRequired, "name"));
        }
        else if (source.Name.Trim().Length > SecretSource.MaxNameLength || source.Name.Any(char.IsControl))
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "name"));
        }

        if (source.RefreshMinutes is < SecretSource.MinRefreshMinutes or > SecretSource.MaxRefreshMinutes)
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "refreshMinutes"));
        }

        if (source.MaxStaleHours is < 0 or > SecretSource.MaxMaxStaleHours)
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "maxStaleHours"));
        }

        if (!TryResolve(source.Kind, out var provider))
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.UnknownKind, "kind"));
            return problems;
        }

        var fields = provider.Description.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var (name, value) in source.Settings)
        {
            if (!fields.TryGetValue(name, out var field))
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "settings." + name));
            }
            else if (field.IsSecret)
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SecretValueNotAllowed, "settings." + name));
            }
            else if (field.Kind == SecretSourceFieldKind.Choice && (source.GetString(name) is not { } choice || !field.Choices.Contains(choice, StringComparer.Ordinal)))
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "settings." + name));
            }
            else if (field.Kind == SecretSourceFieldKind.Switch && source.GetBoolean(name) is null && value is not null)
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "settings." + name));
            }
        }

        foreach (var field in provider.Description.Fields.Where(f => f.Required && !f.IsSecret && f.IsVisible(n => source.GetString(n) ?? Default(provider, n))))
        {
            if (source.GetString(field.Name) is null && field.Default is null)
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingRequired, "settings." + field.Name));
            }
        }

        problems.AddRange(provider.Validate(source).Select(d => d with { Field = d.Field is null ? null : "settings." + d.Field }));
        return problems;
    }

    public static string? Default(ISecretSourceProvider provider, string name)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.Description.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))?.Default;
    }

    public static string? Setting(ISecretSourceProvider provider, SecretSource source, string name)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.GetString(name) ?? Default(provider, name);
    }
}
