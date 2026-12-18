using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Jobs;
using Laganor.Core.Preflight;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Persistence.Json;
using Laganor.Persistence.Settings;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class StoredJsonShapeTests
{
    private static readonly (string Migration, string Shape)[] _recorded =
    [
        ("20261216160827_StagingShare", "0d2183bd78631321"),
        ("20261218103813_UpdateCheck", "ad381eb4ab0a5dcb"),
        ("20261218115428_KeepPerDay", "7bd7f072dc13a928"),
    ];

    private static readonly Type[] _storedTypes =
    [
        typeof(BackupCopyResult), typeof(BandwidthWindow), typeof(BackupWindow), typeof(RestoreDrillPlan), typeof(DatabaseSelectionOptions),
        typeof(DirectWriteSettings), typeof(JobRetry), typeof(JobRules), typeof(JobSchedule), typeof(JobScope), typeof(ArtifactPart), typeof(CopyPart),
        typeof(JobTarget), typeof(PreflightCheck), typeof(StagingShareSettings), typeof(StorageRetentionPolicy), typeof(StorageRetryOptions),
    ];

    [Fact]
    public void EveryChangeToAStoredJsonShapeComesWithAMigration()
    {
        var shape = Hash(Describe());
        var latest = typeof(PersistenceJson).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id)
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .Last();
        var last = _recorded[^1];

        Assert.True(
            shape == last.Shape,
            $"A JSON document stored in the database changed shape ({shape}). An older Laganor cannot read it, so add a migration (an empty one is enough) and record it with this shape at the end of _recorded.");
        Assert.Equal(latest, last.Migration);
        Assert.Equal(_recorded.Length, _recorded.Select(r => r.Migration).Distinct(StringComparer.Ordinal).Count());
    }

    private static string Describe()
    {
        var text = new StringBuilder();
        var seen = new HashSet<Type>();
        foreach (var type in _storedTypes.Concat(SettingsSections.All.Select(s => s.ValueType)))
        {
            Walk(type, text, seen);
        }

        return text.ToString();
    }

    private static void Walk(Type type, StringBuilder text, HashSet<Type> seen)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (!seen.Add(type))
        {
            return;
        }

        if (type.IsEnum)
        {
            var values = Enum.GetNames(type).Select(name => JsonSerializer.Serialize(Enum.Parse(type, name), PersistenceJson.Options));
            text.Append(type.FullName).Append(" enum ").AppendJoin(',', values).Append('\n');
            return;
        }

        var info = PersistenceJson.Options.GetTypeInfo(type);
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object:
                text.Append(type.FullName).Append(" {");
                foreach (var property in info.Properties)
                {
                    text.Append(' ').Append(property.Name).Append(':').Append(Name(property.PropertyType));
                }

                text.Append(" }\n");
                foreach (var property in info.Properties)
                {
                    Walk(property.PropertyType, text, seen);
                }

                break;
            case JsonTypeInfoKind.Enumerable:
                Walk(info.ElementType!, text, seen);
                break;
            case JsonTypeInfoKind.Dictionary:
                Walk(info.KeyType!, text, seen);
                Walk(info.ElementType!, text, seen);
                break;
            default:
                break;
        }
    }

    private static string Name(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsGenericType
            ? type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)] + "<" + string.Join(",", type.GetGenericArguments().Select(Name)) + ">"
            : type.IsArray ? Name(type.GetElementType()!) + "[]" : type.Name;
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
}
