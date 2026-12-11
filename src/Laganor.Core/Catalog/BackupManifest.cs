using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Laganor.Core.Crypto;

namespace Laganor.Core.Catalog;

public sealed record BackupManifest
{
    public const int CurrentVersion = 1;
    public const int MaxDocumentBytes = 1024 * 1024;

    public int ManifestVersion { get; init; } = CurrentVersion;

    public required string ArtifactId { get; init; }

    public string ProductVersion { get; init; } = "";

    public required string EngineId { get; init; }

    public required string SourceId { get; init; }

    public required string Unit { get; init; }

    public string UnitKind { get; init; } = ArtifactNames.DatabaseUnit;

    public string BackupKind { get; init; } = ArtifactNames.FullBackup;

    public string? MethodId { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    public DateTimeOffset FinishedUtc { get; init; }

    public string TargetId { get; init; } = "";

    public DateTimeOffset CreatedUtc { get; init; }

    public long PlaintextSize { get; init; }

    public string? PlaintextSha256 { get; init; }

    public long CiphertextSize { get; init; }

    public string? CiphertextSha256 { get; init; }

    public string? DataObjectKey { get; init; }

    public ManifestEncryption? Encryption { get; init; }

    public IReadOnlyList<ManifestPart> Parts { get; init; } = [];

    public JsonObject EngineMetadata { get; init; } = [];

    public string? ParentArtifactId { get; init; }

    public bool CopyOnly { get; init; }

    public string? JobId { get; init; }

    public CatalogArtifact ToArtifact() => new()
    {
        ArtifactId = ArtifactId,
        SourceId = SourceId,
        EngineId = EngineId,
        Unit = Unit,
        UnitKind = UnitKind,
        BackupKind = BackupKind,
        MethodId = MethodId,
        StartedUtc = StartedUtc,
        FinishedUtc = FinishedUtc,
        PlaintextSize = PlaintextSize,
        PlaintextSha256 = PlaintextSha256,
        Encrypted = Encryption is not null,
        KeyId = Encryption?.KeyId,
        ChunkSize = Encryption?.ChunkSize,
        ProductVersion = ProductVersion,
        ParentArtifactId = ParentArtifactId,
        CopyOnly = CopyOnly,
        JobId = JobId,
        EngineMetadata = EngineMetadata.ToJsonString(ManifestSerializer.CompactOptions),
        Parts = [.. Parts.Select(p => new ArtifactPart(p.Name, p.PlaintextSize, p.PlaintextSha256) { DecodedSize = p.DecodedSize })],
    };

    public CatalogCopy ToCopy(string targetId, string manifestKey, CopyState state, DateTimeOffset stateChangedUtc) => new()
    {
        ArtifactId = ArtifactId,
        TargetId = targetId,
        State = state,
        ManifestKey = manifestKey,
        DataObjectKey = DataObjectKey,
        CiphertextSize = CiphertextSize,
        CiphertextSha256 = CiphertextSha256,
        Parts = [.. Parts.Select(p => new CopyPart(p.Name, p.Key, p.CiphertextSize, p.CiphertextSha256))],
        CreatedUtc = CreatedUtc,
        CommittedUtc = CreatedUtc,
        StateChangedUtc = stateChangedUtc,
    };
}

public sealed record ManifestEncryption
{
    public int FormatVersion { get; init; } = BackupFileHeader.FormatVersion1;

    public required string KeyId { get; init; }

    public int ChunkSize { get; init; }
}

public sealed record ManifestPart
{
    public required string Name { get; init; }

    public required string Key { get; init; }

    public long PlaintextSize { get; init; }

    public required string PlaintextSha256 { get; init; }

    public long CiphertextSize { get; init; }

    public required string CiphertextSha256 { get; init; }

    public long? DecodedSize { get; init; }
}

public static class ManifestErrors
{
    public const string Invalid = "core.manifest-invalid";
    public const string VersionUnsupported = "core.manifest-version-unsupported";
    public const string TooLarge = "core.manifest-too-large";
    public const string Unencrypted = "core.manifest-unencrypted";
    public const string Mismatch = "core.manifest-mismatch";
}

public sealed class ManifestException : Exception
{
    public ManifestException()
    {
    }

    public ManifestException(string message)
        : base(message)
    {
    }

    public ManifestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ManifestException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    public string Code { get; } = ManifestErrors.Invalid;
}

public static class ManifestSerializer
{
    public static JsonSerializerOptions Options { get; } = Create(indented: true);

    internal static JsonSerializerOptions CompactOptions { get; } = Create(indented: false);

    public static byte[] Serialize(BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return JsonSerializer.SerializeToUtf8Bytes(manifest, Options);
    }

    public static BackupManifest Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > BackupManifest.MaxDocumentBytes)
        {
            throw new ManifestException(ManifestErrors.TooLarge, "The manifest is larger than the format allows.");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(utf8);
        }
        catch (JsonException ex)
        {
            throw new ManifestException(ManifestErrors.Invalid, "The manifest is not valid JSON.", ex);
        }

        if (root is not JsonObject document
            || !document.TryGetPropertyValue("manifestVersion", out var versionNode)
            || versionNode is not JsonValue versionValue
            || !versionValue.TryGetValue<int>(out var version))
        {
            throw new ManifestException(ManifestErrors.Invalid, "The manifest has no manifestVersion.");
        }

        if (version != BackupManifest.CurrentVersion)
        {
            throw new ManifestException(
                ManifestErrors.VersionUnsupported,
                $"Manifest version {version} is not supported; this version of Laganor reads version {BackupManifest.CurrentVersion}.");
        }

        BackupManifest? manifest;
        try
        {
            manifest = document.Deserialize<BackupManifest>(Options);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new ManifestException(ManifestErrors.Invalid, "The manifest does not have the expected shape.", ex);
        }

        return Validate(manifest ?? throw new ManifestException(ManifestErrors.Invalid, "The manifest is empty."));
    }

    public static BackupManifest Validate(BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!ArtifactKeys.IsValidArtifactId(manifest.ArtifactId)
            || string.IsNullOrWhiteSpace(manifest.SourceId)
            || string.IsNullOrWhiteSpace(manifest.EngineId)
            || manifest.Unit is null
            || manifest.Parts is not { Count: > 0 }
            || manifest.PlaintextSize < 0
            || manifest.CiphertextSize < 0
            || manifest.EngineMetadata is null
            || (manifest.ParentArtifactId is not null && !ArtifactKeys.IsValidArtifactId(manifest.ParentArtifactId))
            || (manifest.JobId is not null && !Jobs.BackupJob.IsValidId(manifest.JobId)))
        {
            throw new ManifestException(ManifestErrors.Invalid, "The manifest is missing required fields.");
        }

        foreach (var part in manifest.Parts)
        {
            if (part is null
                || string.IsNullOrWhiteSpace(part.Name)
                || !Storage.StorageKey.IsValid(part.Key)
                || part.PlaintextSize < 0
                || part.CiphertextSize < 0
                || !IsSha256Hex(part.PlaintextSha256)
                || !IsSha256Hex(part.CiphertextSha256))
            {
                throw new ManifestException(ManifestErrors.Invalid, "A manifest part is missing required fields.");
            }
        }

        if (manifest.Encryption is { } encryption
            && (encryption.FormatVersion != BackupFileHeader.FormatVersion1
                || !KeyId.TryParse(encryption.KeyId, out _)
                || !BackupCipher.IsValidChunkSize(encryption.ChunkSize)))
        {
            throw new ManifestException(ManifestErrors.Invalid, "The manifest's encryption section is not valid.");
        }

        return manifest;
    }

    public static bool IsSha256Hex(string? value)
        => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    public static string Describe(BackupManifest manifest)
        => Encoding.UTF8.GetString(Serialize(manifest));

    private static JsonSerializerOptions Create(bool indented)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            NumberHandling = JsonNumberHandling.Strict,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            RespectNullableAnnotations = true,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
