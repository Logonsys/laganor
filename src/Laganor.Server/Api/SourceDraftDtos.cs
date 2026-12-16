using Laganor.Core.Engines;

namespace Laganor.Server.Api;

public sealed class SourceDraftRequest
{
    public string? Engine { get; set; }

    public string? Name { get; set; }

    public string? Id { get; set; }

    public ConnectionRequest? Connection { get; set; }

    public SignInMode? SignIn { get; set; }

    public bool? Encrypt { get; set; }

    public bool? AcceptUnverifiedCertificate { get; set; }

    public string? CertificateAuthorityPath { get; set; }

    public DatabaseSelectionRequest? Databases { get; set; }

    public string? StagingDirectory { get; set; }

    public string? ServerStagingDirectory { get; set; }

    public string? Password { get; set; }

    public IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? SecretReferences { get; set; }

    public string? FromSourceId { get; set; }

    public StagingShareRequest? StagingShare { get; set; }
}

public sealed class AcknowledgementRequest
{
    public string? Kind { get; set; }

    public string? Finding { get; set; }
}

public sealed class SaveDraftRequest
{
    public bool? Enable { get; set; }
}

public sealed record TextWithValuesDto(string Template, IReadOnlyDictionary<string, string> Values);

public sealed record DraftAcknowledgementDto(string Kind, string Finding);

public sealed record DraftChecksDto(DateTimeOffset RunUtc, bool Current, int Failed, int Warnings, PreflightResultDto Result);

public sealed record SourceDraftDto(
    string Id,
    string Engine,
    string Name,
    string? RequestedId,
    string EffectiveId,
    string? IdProblem,
    ConnectionDto Connection,
    SignInMode SignIn,
    bool Encrypt,
    bool AcceptUnverifiedCertificate,
    string? CertificateAuthorityPath,
    DatabaseSelectionDto Databases,
    string StagingDirectory,
    string? ServerStagingDirectory,
    string DefaultStagingDirectory,
    bool PasswordSet,
    long Revision,
    DateTimeOffset ExpiresUtc,
    DraftChecksDto? Checks,
    IReadOnlyList<DraftAcknowledgementDto> Acknowledgements,
    bool CanEnable,
    string? EnableBlockedBy)
{
    public string? EditsSourceId { get; init; }

    public bool PasswordStored { get; init; }

    public ExternalSecretReferenceDto? PasswordReference { get; init; }

    public bool SourceEnabled { get; init; }

    public StagingShareDto? StagingShare { get; init; }
}

public sealed record DraftConnectionTestDto(
    bool Success,
    string? ProductName,
    string? ProductVersion,
    string? Edition,
    string? LoginName,
    long ElapsedMilliseconds,
    DiagnosticDto? Diagnostic,
    string? Detail);

public sealed record DraftDatabaseDto(string Name, string? State, long SizeBytes, bool Online, bool System, string? Detail, string? DetailText);

public sealed record DraftDatabasesDto(string? DetailLabel, IReadOnlyList<DraftDatabaseDto> Databases, DiagnosticDto? Diagnostic, string? ErrorDetail);

public sealed record MachineDto(string HostName, string? Domain, string Kind, string OperatingSystem, string Account, string? NetworkAccount, bool Elevated);

public sealed record StagingFactsDto(
    bool Required,
    string Scenario,
    string Location,
    string? ServerMachine,
    string? ServerDomain,
    string ServerPlatform,
    string? WritesAs,
    string? SeenAs,
    string SeenAsKind,
    MachineDto Agent,
    string DefaultStagingDirectory,
    string? SuggestedAgentDirectory,
    string? SuggestedServerDirectory,
    DiagnosticDto? Diagnostic)
{
    public bool? SeenAsKnownHere { get; init; }

    public StagingShareDto? SuggestedShare { get; init; }

    public bool ShareRecommended { get; init; }
}

public sealed record StagingPathsDto(string AgentDirectory, string? ServerDirectory);

public sealed record StagingStepDto(string Kind, string Shell, string Path, string? Account, string? ShareName, string? Remote);

public sealed record StagingFixReportRequest(IReadOnlyList<string>? Applied, IReadOnlyList<string>? Undo, bool ShareCreated, string? ErrorCode);

public sealed record StagingFixDto(
    string Scenario,
    string Finding,
    TextWithValuesDto Summary,
    bool CanApply,
    TextWithValuesDto? ApplyBlocked,
    string Shell,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> Undo,
    string? ServerShell,
    string? ServerName,
    IReadOnlyList<string> ServerCommands,
    IReadOnlyList<string> ServerUndo,
    IReadOnlyList<TextWithValuesDto> Checklist,
    StagingPathsDto? Paths)
{
    public string? Layout { get; init; }

    public IReadOnlyList<string> Layouts { get; init; } = [];

    public IReadOnlyList<StagingStepDto> Steps { get; init; } = [];
}

public sealed record StagingFixResultDto(IReadOnlyList<string> Applied, IReadOnlyList<string> Undo, bool ShareCreated, SourceDraftDto Draft);

public sealed record CheckAcknowledgementDto(string Kind, string Finding, string AcknowledgedBy, DateTimeOffset AcknowledgedUtc);
