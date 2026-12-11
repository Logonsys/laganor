using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Diagnostics;
using Laganor.Core.Secrets;

namespace Laganor.Core.Storage;

public interface IStorageProviderRegistry
{
    IReadOnlyList<IStorageProvider> Providers { get; }

    bool TryResolve(string? kind, [NotNullWhen(true)] out IStorageProvider? provider);

    IStorageProvider Resolve(string? kind);

    IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target);

    IBackupStorage Create(StorageTarget target);

    ObjectStoreLocation? DescribeForServerWrite(StorageTarget target) => null;
}

public sealed class StorageProviderRegistry : IStorageProviderRegistry
{
    private readonly Dictionary<string, IStorageProvider> _byKind = new(StringComparer.Ordinal);
    private readonly ISecretStore _secrets;

    public StorageProviderRegistry(IEnumerable<IStorageProvider> providers, ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(secrets);
        _secrets = secrets;

        foreach (var provider in providers)
        {
            ValidateProvider(provider);
            if (!_byKind.TryAdd(provider.Kind, provider))
            {
                throw new ArgumentException($"Storage provider '{provider.Kind}' is registered more than once.", nameof(providers));
            }
        }

        Providers = [.. _byKind.Values.OrderBy(p => p.Kind, StringComparer.Ordinal)];
    }

    public IReadOnlyList<IStorageProvider> Providers { get; }

    public static bool IsValidKind([NotNullWhen(true)] string? kind)
        => kind is { Length: <= StorageTarget.MaxKindLength }
           && DiagnosticCode.IsValidSegment(kind)
           && !string.Equals(kind, DiagnosticCode.CoreNamespace, StringComparison.Ordinal)
           && !string.Equals(kind, StorageDiagnostics.Namespace, StringComparison.Ordinal);

    public bool TryResolve(string? kind, [NotNullWhen(true)] out IStorageProvider? provider)
    {
        provider = null;
        return kind is not null && _byKind.TryGetValue(kind, out provider);
    }

    public IStorageProvider Resolve(string? kind)
        => TryResolve(kind, out var provider)
            ? provider
            : throw new StorageException(
                StorageErrorKind.Permanent,
                StorageErrorCodes.UnknownProvider,
                $"Storage provider '{kind}' is not registered. Registered providers: {Describe(Providers)}.");

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var diagnostics = new List<StorageDiagnostic>(StorageTargetRules.Validate(target));
        if (!TryResolve(target.Kind, out var provider))
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.UnknownProvider, "kind"));
            return diagnostics;
        }

        if (target.Settings is not null)
        {
            diagnostics.AddRange(provider.Validate(target));
        }

        return diagnostics;
    }

    public IBackupStorage Create(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var provider = Resolve(target.Kind);
        if (Validate(target).FirstOrDefault(d => d.IsError) is { } first)
        {
            throw new StorageException(
                StorageErrorKind.Permanent,
                first.Code,
                $"Storage target '{target.Id}' is not valid ({first.Code}{(first.Field is null ? "" : $" at {first.Field}")}).");
        }

        return provider.Create(target, new VaultStorageSecretSource(_secrets, target.Id));
    }

    public ObjectStoreLocation? DescribeForServerWrite(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return TryResolve(target.Kind, out var provider) && !Validate(target).Any(d => d.IsError)
            ? provider.DescribeForServerWrite(target, new VaultStorageSecretSource(_secrets, target.Id))
            : null;
    }

    private static void ValidateProvider(IStorageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!IsValidKind(provider.Kind))
        {
            throw new ArgumentException(
                $"'{provider.Kind}' is not a valid storage provider kind: use lower-case letters, digits and inner hyphens, at most {StorageTarget.MaxKindLength} characters, and not '{DiagnosticCode.CoreNamespace}' or '{StorageDiagnostics.Namespace}'.");
        }

        if (provider.Capabilities is null)
        {
            throw new ArgumentException($"Storage provider '{provider.Kind}' declares no capabilities.");
        }

        foreach (var name in provider.SecretNames ?? [])
        {
            if (!StorageSecretNames.IsValidSecretKey(name))
            {
                throw new ArgumentException($"Storage provider '{provider.Kind}' declares the invalid secret name '{name}'.");
            }
        }
    }

    private static string Describe(IReadOnlyList<IStorageProvider> providers)
        => providers.Count == 0 ? "none" : string.Join(", ", providers.Select(p => p.Kind));
}

public static class StorageDiagnostics
{
    public const string Namespace = "storage";

    public static bool IsProviderCode(string kind, string code)
        => DiagnosticCode.IsValid(code)
           && (string.Equals(DiagnosticCode.NamespaceOf(code), kind, StringComparison.Ordinal)
               || string.Equals(DiagnosticCode.NamespaceOf(code), Namespace, StringComparison.Ordinal));
}

public static class StorageSecretNames
{
    public const string Prefix = "storage-";
    public const int MaxSecretKeyLength = 64;

    public static string For(string targetId, string secretKey)
    {
        if (!StorageTarget.IsValidId(targetId))
        {
            throw new ArgumentException($"'{targetId}' is not a valid storage target id.", nameof(targetId));
        }

        if (!IsValidSecretKey(secretKey))
        {
            throw new ArgumentException($"'{secretKey}' is not a valid storage secret name.", nameof(secretKey));
        }

        return $"{Prefix}{targetId}-{secretKey}";
    }

    public static bool IsValidSecretKey([NotNullWhen(true)] string? secretKey)
        => secretKey is { Length: > 0 and <= MaxSecretKeyLength } && DiagnosticCode.IsValidSegment(secretKey);

    public static IReadOnlyList<string> AllFor(IStorageProvider provider, string targetId)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return [.. provider.SecretNames.Select(name => For(targetId, name))];
    }
}

public static class StorageTargetRules
{
    private static readonly string[] _secretMarkers =
    [
        "password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "accountkey", "account_key",
        "privatekey", "private_key", "credential", "passphrase", "connectionstring",
    ];

    public static IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var diagnostics = new List<StorageDiagnostic>();
        if (!StorageTarget.IsValidId(target.Id))
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingInvalid, "id"));
        }

        if (target.Name is null || target.Name.Trim().Length > StorageTarget.MaxNameLength)
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingInvalid, "name"));
        }

        if (!StorageProviderRegistry.IsValidKind(target.Kind))
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingInvalid, "kind"));
        }

        if (target.Settings is null)
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingRequired, "settings"));
        }
        else
        {
            foreach (var path in SecretLikeSettings(target.Settings, "settings"))
            {
                diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SecretValueNotAllowed, path));
            }
        }

        if (target.BandwidthLimitBytesPerSecond is { } limit && limit < StorageTarget.MinBandwidthLimitBytesPerSecond)
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingInvalid, "bandwidthLimitBytesPerSecond"));
        }

        if (target.Retention is { IsValid: false })
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingInvalid, "retention"));
        }

        if (target.BandwidthWindow is { } window && (target.BandwidthLimitBytesPerSecond is null || !window.IsValid))
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingInvalid, "bandwidthWindow"));
        }

        if (target.Retry is null
            || target.Retry.MaxAttempts is < 1 or > StorageRetryOptions.MaxAttemptsLimit
            || target.Retry.InitialDelay < TimeSpan.Zero
            || target.Retry.MaxDelay < target.Retry.InitialDelay
            || target.Retry.MaxDelay > TimeSpan.FromHours(1))
        {
            diagnostics.Add(new StorageDiagnostic(StorageErrorCodes.SettingInvalid, "retry"));
        }

        return diagnostics;
    }

    public static bool LooksLikeSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.EndsWith("SecretName", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("secret_name", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("secret-name", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var compact = name.Replace("-", "", StringComparison.Ordinal);
        return _secretMarkers.Any(m => compact.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SecretLikeSettings(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    var child = new StringBuilder(path).Append('.').Append(name).ToString();
                    if (LooksLikeSecretName(name))
                    {
                        yield return child;
                    }

                    foreach (var nested in SecretLikeSettings(value, child))
                    {
                        yield return nested;
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    foreach (var nested in SecretLikeSettings(array[i], $"{path}[{i}]"))
                    {
                        yield return nested;
                    }
                }

                break;
        }
    }
}

internal sealed class VaultStorageSecretSource(ISecretStore store, string targetId) : IStorageSecretSource
{
    public byte[]? GetBytes(string name) => store.GetBytes(StorageSecretNames.For(targetId, name));

    public string? GetString(string name) => store.GetString(StorageSecretNames.For(targetId, name));
}
