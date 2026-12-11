using System.Reflection;
using System.Text.RegularExpressions;
using Laganor.Core.Configuration;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Transfer;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed partial class SecretColumnGuardTests
{
    private static readonly HashSet<string> _allowedColumns = new(StringComparer.Ordinal)
    {
        "users.password_hash",
        "users.password_changed_utc",
        "users.password_change_required",
        "sessions.token_hash",
        "api_tokens.token_hash",
        "api_tokens.token_prefix",
        "catalog_artifacts.key_id",
        "key_escrows.key_id",
        "catalog_copies.manifest_key",
        "catalog_copies.data_object_key",
    };

    private static readonly HashSet<string> _allowedProperties = new(StringComparer.Ordinal)
    {
        "SecurityOptions.MinimumPasswordLength",
        "SecurityOptions.ApiTokenMaxLifetimeDays",
        "SsoOptions.PasswordSignIn",
        "ConfigurationDocument.SecretNames",
        "ConfigurationDocument.SecretSources",
        "ConfigurationDocument.SecretReferences",
    };

    [Fact]
    public async Task NoModelColumnLooksLikeAStoredSecret()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();

        var columns = db.Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties().Select(p => $"{e.GetTableName()}.{p.GetColumnName()}"))
            .ToList();

        Assert.NotEmpty(columns);
        Assert.DoesNotContain(columns, LooksSecret);
        Assert.Contains("server_profiles.connection_password_secret_name", columns);
    }

    [Fact]
    public async Task NoColumnInTheMigratedSchemaLooksLikeAStoredSecret()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var connection = database.OpenRaw();
        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var columns = new List<string>();
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                columns.Add($"{table}.{reader.GetString(0)}");
            }
        }

        Assert.Contains("audit_log.hash", columns);
        Assert.Contains("storage_targets.settings", columns);
        Assert.DoesNotContain(columns, LooksSecret);
    }

    [Fact]
    public async Task StorageTargetSettingsCannotHoldSecretsThroughAnyEntryPoint()
    {
        await using var database = await TestDatabase.CreateAsync();
        var target = Laganor.Storage.Contract.InMemoryStorageProvider.Target("nas");
        target.Settings["auth"] = new System.Text.Json.Nodes.JsonObject { ["clientSecret"] = "value" };
        var document = new ConfigurationDocument { StorageTargets = [StorageTargetDocument.From(target)] };

        var create = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Targets.CreateAsync(target, cancellationToken: TestContext.Current.CancellationToken));
        var import = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Transfer.ImportAsync(document, TestContext.Current.CancellationToken));

        Assert.Contains(create.Errors, e => e.Field == "settings.auth.clientSecret" && e.Code == Core.Storage.StorageErrorCodes.SecretValueNotAllowed);
        Assert.Contains(import.Errors, e => e.Field == "storageTargets[0].settings.auth.clientSecret");
        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM storage_targets"));
    }

    [Fact]
    public void NoStoredDocumentPropertyLooksLikeAStoredSecret()
    {
        var types = SettingsSections.All.Select(s => s.ValueType)
            .Append(typeof(ServerProfile))
            .Append(typeof(ConfigurationDocument))
            .Append(typeof(Core.Storage.StorageTarget))
            .Append(typeof(Core.Notifications.NotificationChannel));

        var properties = types.SelectMany(t => PropertyPaths(t, t.Name, [])).ToList();

        Assert.DoesNotContain(properties.Where(p => !_allowedProperties.Contains(p)), p => LooksSecret(p.Split('.')[^1]));
    }

    [Theory]
    [InlineData("connection_password", true)]
    [InlineData("api_token", true)]
    [InlineData("SmtpPassword", true)]
    [InlineData("private_key", true)]
    [InlineData("encryption_key", true)]
    [InlineData("connection_password_secret_name", false)]
    [InlineData("PasswordSecretName", false)]
    [InlineData("hash", false)]
    public void TheGuardRecognisesSecretLikeNames(string name, bool expected)
        => Assert.Equal(expected, LooksSecret(name));

    private static bool LooksSecret(string qualified)
    {
        var name = qualified.Split('.')[^1];
        if (_allowedColumns.Contains(qualified))
        {
            return false;
        }

        if (name.EndsWith("secret_name", StringComparison.OrdinalIgnoreCase) || name.EndsWith("SecretName", StringComparison.Ordinal))
        {
            return false;
        }

        return SecretPattern().IsMatch(name);
    }

    private static IEnumerable<string> PropertyPaths(Type type, string prefix, HashSet<Type> seen)
    {
        if (!seen.Add(type))
        {
            yield break;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var path = $"{prefix}.{property.Name}";
            yield return path;
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (propertyType.IsClass && propertyType != typeof(string) && propertyType.Namespace?.StartsWith("Laganor", StringComparison.Ordinal) == true)
            {
                foreach (var nested in PropertyPaths(propertyType, path, seen))
                {
                    yield return nested;
                }
            }

            if (propertyType.IsGenericType)
            {
                foreach (var argument in propertyType.GetGenericArguments().Where(a => a.Namespace?.StartsWith("Laganor", StringComparison.Ordinal) == true))
                {
                    foreach (var nested in PropertyPaths(argument, path, seen))
                    {
                        yield return nested;
                    }
                }
            }
        }
    }

    [GeneratedRegex("password|passwd|pwd|secret|token|key|credential|passphrase", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();
}
