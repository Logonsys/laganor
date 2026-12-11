using System.Globalization;
using System.Text.Json.Serialization;
using Laganor.Core.Crypto;
using Laganor.Core.Diagnostics;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Restore;
using Laganor.Core.Storage;
using Laganor.Engines.MySql;
using Laganor.Engines.PostgreSql;

namespace Laganor.Server.Api;

public sealed record DiagnosticDto(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("severity")] DiagnosticSeverity Severity,
    [property: JsonPropertyName("message")] string Message)
{
    [JsonPropertyName("field")]
    public string? Field { get; init; }

    [JsonPropertyName("fix")]
    public string? Fix { get; init; }

    public static DiagnosticDto From(StorageDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return new DiagnosticDto(diagnostic.Code, diagnostic.Severity, DiagnosticText.Message(diagnostic.Code))
        {
            Field = diagnostic.Field,
            Fix = DiagnosticText.Fix(diagnostic.Code),
        };
    }

    public static DiagnosticDto Of(string code, DiagnosticSeverity severity = DiagnosticSeverity.Error, string? engineId = null)
        => new(code, severity, DiagnosticText.Message(code, engineId)) { Fix = DiagnosticText.Fix(code, engineId) };
}

public static class DiagnosticText
{
    public const string FixSuffix = ".fix";

    public static string Message(string code, string? engineId = null, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        return EngineText(code, engineId, fix: false, culture)
               ?? ApiText.Find(code, culture)
               ?? ApiText.Get(ApiCodes.DiagnosticUnknown, culture);
    }

    public static string? Fix(string code, string? engineId = null, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        return EngineText(code, engineId, fix: true, culture) ?? ApiText.Find(code + FixSuffix, culture);
    }

    public static DiagnosticSeverity SeverityOf(CheckStatus status) => status switch
    {
        CheckStatus.Error => DiagnosticSeverity.Error,
        CheckStatus.Warning => DiagnosticSeverity.Warning,
        _ => DiagnosticSeverity.Information,
    };

    private static string? EngineText(string code, string? engineId, bool fix, CultureInfo? culture)
    {
        var space = DiagnosticCode.IsValid(code) ? DiagnosticCode.NamespaceOf(code) : null;
        var engine = space is DiagnosticCode.CoreNamespace ? engineId : space;
        return engine switch
        {
            PostgreSqlEngine.EngineId => fix ? PostgreSqlText.Fix(code, culture) : PostgreSqlText.Describe(code, culture),
            MySqlEngine.EngineId or MariaDbEngine.EngineId => fix ? MySqlText.Fix(code, culture) : MySqlText.Describe(code, culture),
            _ => null,
        };
    }
}

public static class DomainErrors
{
    public static ApiException? Translate(Exception exception) => exception switch
    {
        StorageException storage => Storage(storage),
        UnknownEngineException => new ApiException(StatusCodes.Status400BadRequest, EngineErrorCodes.UnknownEngine),
        EngineOperationException engine => new ApiException(
            engine.Code switch
            {
                EngineErrorCodes.CapabilityNotSupported => StatusCodes.Status409Conflict,
                EngineErrorCodes.InvalidSetting or EngineErrorCodes.ProvisioningPasswordRequired => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status502BadGateway,
            },
            engine.Code),
        KeyringException keyring => new ApiException(KeyringStatus(keyring.Code), keyring.Code),
        BackupEncryptionException encryption => new ApiException(StatusCodes.Status409Conflict, encryption.Code),
        RestoreException restore => new ApiException(StatusCodes.Status422UnprocessableEntity, restore.Failure),
        _ => null,
    };

    public static string CodeOf(Exception exception) => exception switch
    {
        StorageException storage => storage.Code,
        EngineOperationException engine => engine.Code,
        UnknownEngineException => EngineErrorCodes.UnknownEngine,
        KeyringException keyring => keyring.Code,
        BackupEncryptionException encryption => encryption.Code,
        RestoreException restore => restore.Failure,
        ApiException api => api.Code,
        _ => ApiCodes.InternalError,
    };

    private static ApiException Storage(StorageException exception)
    {
        var status = exception.Kind switch
        {
            StorageErrorKind.ImmutableRefused => StatusCodes.Status409Conflict,
            StorageErrorKind.NotFound when exception.Code == StorageErrorCodes.TargetNotFound => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status502BadGateway,
        };
        return new ApiException(status, exception.Code) { RetainUntilUtc = exception.RetainUntilUtc };
    }

    private static int KeyringStatus(string code) => code switch
    {
        KeyringErrors.KeyNotFound => StatusCodes.Status404NotFound,
        KeyringErrors.EscrowPassphraseTooShort or KeyringErrors.EscrowWrongPassphrase or KeyringErrors.EscrowMalformed
            or KeyringErrors.EscrowUnsupportedVersion or KeyringErrors.EscrowKeyIdMismatch or KeyringErrors.RemovalNotConfirmed
            => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status409Conflict,
    };
}
