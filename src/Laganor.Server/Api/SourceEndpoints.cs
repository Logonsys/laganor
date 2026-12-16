using System.Globalization;
using System.Text.Json.Nodes;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Preflight;
using Laganor.Core.Scheduling;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.History;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Laganor.Server.Scheduling;

namespace Laganor.Server.Api;

public static class SourceEndpoints
{
    public const string TargetType = "source";
    public const string PasswordSecret = "password";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var sources = api.MapGroup("/sources");
        sources.MapGet("/", ListAsync).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<SourceDto>>("ListSources");
        sources.MapPost("/", CreateAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("CreateSource", StatusCodes.Status201Created);
        sources.MapPost("/test-connection", TestUnsavedAsync).RequireAuthorization(Policies.Operate).Returns<ConnectionTestDto>("TestUnsavedSourceConnection");
        sources.MapGet("/{id}", GetAsync).RequireAuthorization(Policies.Read).Returns<SourceDto>("GetSource");
        sources.MapPut("/{id}", UpdateAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("UpdateSource");
        sources.MapDelete("/{id}", DeleteAsync).RequireAuthorization(Policies.Administer).ReturnsNothing("DeleteSource");
        sources.MapPost("/{id}/enable", (HttpContext c, string id, IServerProfileRepository r, AuditWriter a) => SetEnabledAsync(c, id, true, r, a))
            .RequireAuthorization(Policies.Administer).Returns<SourceDto>("EnableSource");
        sources.MapPost("/{id}/disable", (HttpContext c, string id, IServerProfileRepository r, AuditWriter a) => SetEnabledAsync(c, id, false, r, a))
            .RequireAuthorization(Policies.Administer).Returns<SourceDto>("DisableSource");
        sources.MapPost("/{id}/test-connection", TestSavedAsync).RequireAuthorization(Policies.Operate).Returns<ConnectionTestDto>("TestSourceConnection");
        sources.MapGet("/{id}/units", ListUnitsAsync).RequireAuthorization(Policies.Operate).Returns<UnitListDto>("ListSourceUnits");
        sources.MapPost("/{id}/preflight", StartPreflightAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartSourcePreflight");
        sources.MapPost("/{id}/provision", ProvisionAsync).RequireAuthorization(Policies.Administer).Returns<ProvisionResultDto>("ProvisionSourceLogin");
        sources.MapPost("/{id}/runs", StartRunAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartRun");
    }

    public static SourceDto ToDto(StoredServerProfile stored, ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(secrets);
        var p = stored.Profile;
        return new SourceDto(
            p.Id,
            p.Name,
            p.Enabled,
            p.Engine,
            new ConnectionDto(p.Connection.Host, p.Connection.Port, p.Connection.UserName, p.Connection.ConnectTimeoutSeconds),
            Verbatim(p.EngineSettings),
            new DatabaseSelectionDto(p.Databases.Mode, p.Databases.Include, p.Databases.Exclude, p.Databases.IncludeSystemDatabases),
            p.StagingDirectory,
            p.ServerStagingDirectory,
            p.StoragePrefix,
            p.StorageTargets,
            [ExternalSecretBinding.State(secrets, PasswordSecret, PasswordSecretName(p))],
            stored.CreatedUtc,
            stored.UpdatedUtc,
            stored.Version)
        {
            JobCount = p.Jobs.Count,
            Window = JobMapping.WindowDto(p.Window),
            Objective = JobMapping.ObjectiveDto(p.Objective),
            PausedUntilUtc = p.PausedUntilUtc,
            DirectWrite = DirectWriteEndpoints.ToDto(p.DirectWrite),
            StagingShare = StagingShareEndpoints.ToDto(p.StagingShare, secrets),
        };
    }

    public static string PasswordSecretName(ServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return string.IsNullOrWhiteSpace(profile.Connection.PasswordSecretName)
            ? profile.DefaultPasswordSecretName
            : profile.Connection.PasswordSecretName.Trim();
    }

    public static async Task<StoredServerProfile> RequireAsync(IServerProfileRepository profiles, string id, CancellationToken cancellationToken)
        => await profiles.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();

    private static async Task<IResult> ListAsync(HttpContext context, IServerProfileRepository profiles, ISecretStore secrets)
    {
        var list = await profiles.ListAsync(context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(list.OrderBy(p => p.Profile.Id, StringComparer.Ordinal).Select(p => ToDto(p, secrets)).ToList());
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, IServerProfileRepository profiles, ISecretStore secrets)
    {
        var stored = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, stored.Version);
        return TypedResults.Ok(ToDto(stored, secrets));
    }

    private static async Task<IResult> CreateAsync(
        HttpContext context,
        SourceRequest? body,
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        ISecretStore secrets,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var existing = await profiles.ListAsync(context.RequestAborted).ConfigureAwait(false);
        await RequireKnownTargetsAsync(context, request).ConfigureAwait(false);
        var profile = Build(request, null, engines);
        ExternalSecretBinding.Validate(context, request.SecretReferences, [PasswordSecret], PasswordValues(request));
        profile.Id = string.IsNullOrWhiteSpace(request.Id) ? ServerProfile.MakeId(request.Name, existing.Select(p => p.Profile.Id)) : request.Id.Trim();
        profile.Jobs = [DefaultJob(request.Cron, context)];
        var created = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "source.created",
                TargetType,
                profile.Id,
                () => profiles.CreateAsync(profile, context.RequestAborted),
                s => Detail(s.Profile, PasswordChanged(request)))
            .ConfigureAwait(false);
        ApplyPassword(secrets, created.Profile, request.Password);
        StagingShareEndpoints.ApplyPassword(secrets, created.Profile.StagingShare, request.StagingShare);
        ExternalSecretBinding.Apply(secrets, request.SecretReferences, _ => PasswordSecretName(created.Profile));
        ETags.Set(context.Response, created.Version);
        return TypedResults.Created($"/api/v1/sources/{created.Profile.Id}", ToDto(created, secrets));
    }

    private static async Task<IResult> UpdateAsync(
        HttpContext context,
        string id,
        SourceRequest? body,
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        ISecretStore secrets,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var version = ETags.RequireIfMatch(context.Request);
        var current = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        if (request.Id is not null && !string.Equals(request.Id, id, StringComparison.Ordinal))
        {
            throw ApiException.Validation("id", ValidationCodes.Immutable);
        }

        if (request.Cron is not null)
        {
            throw ApiException.Validation("cron", ApiCodes.ValueNotAllowed);
        }

        await RequireKnownTargetsAsync(context, request).ConfigureAwait(false);
        var profile = Build(request, current.Profile, engines);
        ExternalSecretBinding.Validate(context, request.SecretReferences, [PasswordSecret], PasswordValues(request));
        profile.Id = id;
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "source.updated",
                TargetType,
                id,
                () => profiles.UpdateAsync(profile, version, context.RequestAborted),
                s => Detail(s.Profile, PasswordChanged(request), TargetsChanged(current.Profile, s.Profile)))
            .ConfigureAwait(false);
        ApplyPassword(secrets, updated.Profile, request.Password);
        StagingShareEndpoints.ApplyPassword(secrets, updated.Profile.StagingShare, request.StagingShare);
        ExternalSecretBinding.Apply(secrets, request.SecretReferences, _ => PasswordSecretName(updated.Profile));
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(ToDto(updated, secrets));
    }

    private static async Task<IResult> DeleteAsync(
        HttpContext context,
        string id,
        IServerProfileRepository profiles,
        OperationManager operations,
        IRunLock runLock,
        ISecretStore secrets,
        AuditWriter audit)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var current = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        if (operations.List().Any(o => o.Kind == OperationKind.Backup && !o.IsFinished && string.Equals(o.Scope.SourceId, id, StringComparison.Ordinal)) || runLock.IsRunning(id))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.RunAlreadyRunning);
        }

        await EndpointSupport.AuditedAsync(
                context,
                audit,
                "source.deleted",
                TargetType,
                id,
                async () =>
                {
                    await profiles.DeleteAsync(id, version, context.RequestAborted).ConfigureAwait(false);
                    return true;
                })
            .ConfigureAwait(false);
        secrets.Delete(PasswordSecretName(current.Profile));
        return TypedResults.NoContent();
    }

    private static async Task<IResult> SetEnabledAsync(HttpContext context, string id, bool enabled, IServerProfileRepository profiles, AuditWriter audit)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var current = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var profile = current.Profile.Clone();
        profile.Enabled = enabled;
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                enabled ? "source.enabled" : "source.disabled",
                TargetType,
                id,
                () => profiles.UpdateAsync(profile, version, context.RequestAborted))
            .ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        var secrets = context.RequestServices.GetRequiredService<ISecretStore>();
        return TypedResults.Ok(ToDto(updated, secrets));
    }

    private static async Task<IResult> TestUnsavedAsync(HttpContext context, SourceRequest? body, IServerProfileRepository profiles, IDatabaseEngineRegistry engines)
    {
        var request = EndpointSupport.Require(body);
        var profile = Build(request, null, engines);
        profile.Id = UnsavedId;
        profile.Connection.PasswordSecretName = null;
        TransientCredential? credential = request.Password is not null && !string.IsNullOrWhiteSpace(profile.Connection.UserName)
            ? TransientCredential.WithPassword(profile.Connection.UserName.Trim(), request.Password)
            : null;
        if (credential is null && !string.IsNullOrWhiteSpace(request.Id)
            && await profiles.GetAsync(request.Id.Trim(), context.RequestAborted).ConfigureAwait(false) is { } stored
            && SameTarget(stored.Profile, profile))
        {
            profile.Id = stored.Profile.Id;
            profile.Connection.PasswordSecretName = stored.Profile.Connection.PasswordSecretName;
        }

        return TypedResults.Ok(await TestAsync(engines.Resolve(profile), profile, credential, context.RequestAborted).ConfigureAwait(false));
    }

    internal const string UnsavedId = "-unsaved-";

    internal static bool SameTarget(ServerProfile stored, ServerProfile candidate)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(candidate);
        var storedSettings = stored.EngineSettings;
        var candidateSettings = candidate.EngineSettings;
        return string.Equals(stored.Engine, candidate.Engine, StringComparison.Ordinal)
               && string.Equals(stored.Connection.Host.Trim(), candidate.Connection.Host.Trim(), StringComparison.OrdinalIgnoreCase)
               && stored.Connection.Port == candidate.Connection.Port
               && string.Equals(stored.Connection.UserName?.Trim() ?? "", candidate.Connection.UserName?.Trim() ?? "", StringComparison.Ordinal)
               && storedSettings.Count == candidateSettings.Count
               && storedSettings.All(pair => candidateSettings.TryGetValue(pair.Key, out var value) && string.Equals(pair.Value, value, StringComparison.Ordinal));
    }

    private static async Task<IResult> TestSavedAsync(HttpContext context, string id, IServerProfileRepository profiles, IDatabaseEngineRegistry engines)
    {
        var stored = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(await TestAsync(engines.Resolve(stored.Profile), stored.Profile, null, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<ConnectionTestDto> TestAsync(IDatabaseEngine engine, ServerProfile profile, TransientCredential? credential, CancellationToken cancellationToken)
    {
        ConnectionTestResult result;
        try
        {
            result = await engine.Catalog.TestConnectionAsync(profile, credential, cancellationToken).ConfigureAwait(false);
        }
        catch (EngineOperationException ex)
        {
            return new ConnectionTestDto(false, null, null, 0, DiagnosticDto.Of(ex.Code, DiagnosticSeverity.Error, engine.Id));
        }

        return new ConnectionTestDto(
            result.Success,
            result.ProductVersion,
            result.Edition,
            (long)result.Elapsed.TotalMilliseconds,
            result.Success ? null : DiagnosticDto.Of(PreflightFindings.ConnectionFailed, DiagnosticSeverity.Error, engine.Id));
    }

    private static async Task<IResult> ListUnitsAsync(HttpContext context, string id, IServerProfileRepository profiles, IDatabaseEngineRegistry engines)
    {
        var stored = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var engine = engines.Resolve(stored.Profile);
        var environment = await engine.Catalog.GetEnvironmentAsync(stored.Profile, null, context.RequestAborted).ConfigureAwait(false);
        var all = await engine.Catalog.ListDatabasesAsync(stored.Profile, null, context.RequestAborted).ConfigureAwait(false);
        var selected = DatabaseSelector.Apply(stored.Profile.Databases, all).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var detail = engine.Description.DatabaseDetail;
        var units = all
            .Select(d => new UnitDto(
                d.Name,
                Laganor.Core.Catalog.ArtifactNames.UnitKindOf(d.Unit),
                d.SizeBytes,
                d.IsOnline,
                d.IsSystem,
                d.State,
                selected.Contains(d.Name) || (d.Unit != BackupUnit.Database && engine.Capabilities.Supports(BackupKind.Full, d.Unit)),
                detail is null || d.Detail is null ? null : ApiText.Find(detail + "." + d.Detail) ?? d.Detail))
            .ToList();
        return TypedResults.Ok(new UnitListDto(
            new EnvironmentDto(environment.ProductVersion, environment.Edition, environment.MachineName, environment.LoginName, environment.IsAdministrator, Verbatim(environment.Details)),
            units,
            detail is null ? null : ApiText.Find(detail) ?? detail));
    }

    private static async Task<IResult> StartPreflightAsync(
        HttpContext context,
        string id,
        IServerProfileRepository profiles,
        IServerPreflight preflight,
        IDatabaseEngineRegistry engines,
        ISourceCheckRunStore checkRuns,
        TimeProvider time,
        OperationManager operations,
        AuditWriter audit)
    {
        var stored = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var profile = stored.Profile;
        var engineName = engines.TryResolve(profile.Engine, out var resolved) ? resolved.Description.DisplayName : profile.Engine;
        var actor = context.User.Actor();
        var operation = operations.Start(
            OperationKind.Preflight,
            new OperationScope(SourceId: id),
            actor,
            "preflight:" + id,
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var progress = new SyncProgress<PreflightCheck>(check => ctx.Emit(OperationEventTypes.Check, CheckDto(check, profile.Engine, engineName)));
                var report = await preflight.RunAsync(profile, progress, ctx.Token).ConfigureAwait(false);
                try
                {
                    await checkRuns.SaveAsync(id, time.GetUtcNow(), actor.Name, report.Checks, CancellationToken.None).ConfigureAwait(false);
                }
                catch (PersistenceException)
                {
                }
                return new PreflightResultDto(report.Ready, report.Errors, report.Warnings, [.. report.Checks.Select(c => CheckDto(c, profile.Engine, engineName))]);
            });
        await EndpointSupport.AuditAsync(context, audit, "source.preflight-started", TargetType, id, new JsonObject { ["operationId"] = operation.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> ProvisionAsync(
        HttpContext context,
        string id,
        ProvisionRequest? body,
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        ISecretStore secrets,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var stored = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var profile = stored.Profile;
        var integrated = request.IntegratedAuthentication ?? false;
        if (!integrated && string.IsNullOrWhiteSpace(request.AdminUserName))
        {
            throw ApiException.Validation("adminUserName", ValidationCodes.Required);
        }

        var loginName = string.IsNullOrWhiteSpace(request.LoginName) ? profile.Connection.UserName?.Trim() : request.LoginName.Trim();
        if (string.IsNullOrWhiteSpace(loginName))
        {
            throw ApiException.Validation("loginName", ValidationCodes.Required);
        }

        var engine = engines.Resolve(profile);
        var provisioner = engine.RequireProvisioner();
        var credential = integrated
            ? TransientCredential.Integrated()
            : TransientCredential.WithPassword(request.AdminUserName!.Trim(), request.AdminPassword ?? "");
        IReadOnlyCollection<string> databases = request.Databases is { Count: > 0 } named
            ? named
            : [.. (await engine.Catalog.ListSelectedDatabasesAsync(profile, context.RequestAborted).ConfigureAwait(false)).Select(d => d.Name)];
        var result = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "source.provisioned",
                TargetType,
                id,
                () => provisioner.EnsureBackupLoginAsync(
                    profile,
                    credential,
                    new BackupLoginRequest(loginName, request.LoginIsIntegratedAccount ?? false, request.NewLoginPassword),
                    databases,
                    context.RequestAborted),
                r => new JsonObject
                {
                    ["loginCreated"] = r.LoginCreated,
                    ["granted"] = r.Granted.Count,
                    ["failed"] = r.Failed.Count,
                    ["passwordStored"] = request.NewLoginPassword is not null,
                })
            .ConfigureAwait(false);
        if (request.NewLoginPassword is { Length: > 0 } newPassword && result.Success)
        {
            secrets.SetString(PasswordSecretName(profile), newPassword);
        }

        return TypedResults.Ok(new ProvisionResultDto(
            result.Success,
            result.LoginCreated,
            result.Granted,
            [.. result.Failed.Select(f => new ProvisionFailureDto(f.Database, f.ErrorDetail))]));
    }

    public static string RunKey(string sourceId) => "source:" + sourceId;

    public static BackupJob DefaultJob(string? cron, HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var options = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<LaganorOptions>>().CurrentValue;
        return BackupJob.ImplicitFull(string.IsNullOrWhiteSpace(cron) ? options.Schedule.Cron : cron);
    }

    private static async Task<IResult> StartRunAsync(
        HttpContext context,
        string id,
        StartRunRequest? body,
        IServerProfileRepository profiles,
        IRunLock runLock,
        RunCoordinator runs,
        AuditWriter audit)
    {
        var stored = await RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var units = body?.Units is { Count: > 0 } named ? named.Distinct(StringComparer.Ordinal).ToList() : null;
        if (units is not null && units.Any(string.IsNullOrWhiteSpace))
        {
            throw ApiException.Validation("units", ValidationCodes.InvalidFormat);
        }

        BackupJob? job = null;
        if (body?.JobId is { } jobId)
        {
            job = stored.Profile.FindJob(jobId) ?? throw EndpointSupport.NotFound();
        }

        if (runLock.IsRunning(id, job?.Id))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.RunAlreadyRunning);
        }

        var actor = context.User.Actor();
        var operation = runs.Start(new JobRunStart
        {
            Server = stored.Profile,
            Job = job,
            Units = units,
            Trigger = RunTrigger.Manual,
            Actor = actor,
            StartedBy = actor.Name,
        });
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "run.started",
                TargetType,
                id,
                new JsonObject { ["operationId"] = operation.Id, ["units"] = units is null ? null : units.Count, ["jobId"] = job?.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    public static OperationState EndStateOf(RunOutcome outcome) => outcome switch
    {
        RunOutcome.Succeeded => OperationState.Succeeded,
        RunOutcome.CompletedWithErrors => OperationState.CompletedWithErrors,
        RunOutcome.Cancelled => OperationState.Cancelled,
        _ => OperationState.Failed,
    };

    public const string ContainerSuffix = ".container";

    public static PreflightCheckDto CheckDto(PreflightCheck check, string? engineId, string? engineName = null, IReadOnlyDictionary<string, string>? extra = null)
    {
        ArgumentNullException.ThrowIfNull(check);
        var name = engineName ?? engineId ?? "";
        var arguments = new Dictionary<string, string>(check.Arguments ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var (key, value) in extra ?? new Dictionary<string, string>())
        {
            arguments.TryAdd(key, value);
        }

        return new PreflightCheckDto(
            check.Kind,
            check.Finding,
            DiagnosticText.SeverityOf(check.Status),
            System.Text.Json.JsonNamingPolicy.KebabCaseLower.ConvertName(check.Status.ToString()),
            DiagnosticText.Message(check.Finding, engineId),
            check.Status is CheckStatus.Error or CheckStatus.Warning ? FixText(check.Finding, engineId, arguments, name) : null,
            check.Arguments is null ? null : Verbatim(check.Arguments),
            CheckText.Name(check.Kind, engineId, name),
            CheckText.Detail(check.Finding, engineId, arguments, name),
            check.Detail)
        {
            Acknowledgeable = !check.Permanent && check.Status is CheckStatus.Warning or CheckStatus.Skipped,
        };
    }

    private static string? FixText(string finding, string? engineId, Dictionary<string, string> arguments, string engineName)
    {
        var inContainer = arguments.TryGetValue(PreflightArguments.AgentKind, out var agentKind) && agentKind == PreflightArguments.AgentInContainer;
        var fix = (inContainer && finding == PreflightFindings.StagingNotWritable ? DiagnosticText.Fix(finding + ContainerSuffix, engineId) : null)
                  ?? DiagnosticText.Fix(finding, engineId);
        if (fix is null)
        {
            return null;
        }

        var values = new Dictionary<string, string>(arguments, StringComparer.Ordinal) { [CheckText.EnginePlaceholder] = engineName };
        return CheckText.Fill(fix, values) ?? fix;
    }

    public static JsonObject Verbatim(IEnumerable<KeyValuePair<string, string>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var result = new JsonObject();
        foreach (var (key, value) in values.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            result[key] = value;
        }

        return result;
    }

    internal static ServerProfile Build(SourceRequest request, ServerProfile? current, IDatabaseEngineRegistry engines)
    {
        var errors = new List<(string, string)>();
        var engineId = request.Engine?.Trim() ?? current?.Engine ?? "";
        IDatabaseEngine? engine = null;
        if (string.IsNullOrEmpty(engineId))
        {
            errors.Add(("engine", ValidationCodes.Required));
        }
        else if (!engines.TryResolve(engineId, out engine))
        {
            errors.Add(("engine", EngineErrorCodes.UnknownEngine));
        }

        if (request.Name is null && current is null)
        {
            errors.Add(("name", ValidationCodes.Required));
        }

        var profile = current?.Clone() ?? new ServerProfile();
        profile.Name = request.Name ?? profile.Name;
        profile.Enabled = request.Enabled ?? profile.Enabled;
        profile.Engine = engine?.Id ?? engineId;
        if (request.Connection is { } connection)
        {
            profile.Connection.Host = connection.Host ?? profile.Connection.Host;
            profile.Connection.Port = connection.Port;
            profile.Connection.UserName = connection.UserName;
            profile.Connection.ConnectTimeoutSeconds = connection.ConnectTimeoutSeconds ?? profile.Connection.ConnectTimeoutSeconds;
        }

        if (request.EngineSettings is { } settings)
        {
            profile.EngineSettings = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
            if (engine is not null)
            {
                errors.AddRange(EngineSettingRules.Validate(engine.Settings, settings, "engineSettings", restoreOnly: false));
            }
        }

        if (request.Databases is { } databases)
        {
            profile.Databases = new DatabaseSelectionOptions
            {
                Mode = databases.Mode ?? DatabaseSelectionMode.AllUserDatabases,
                Include = databases.Include ?? [],
                Exclude = databases.Exclude ?? [],
                IncludeSystemDatabases = databases.IncludeSystemDatabases ?? false,
            };
        }

        profile.StagingDirectory = request.StagingDirectory ?? (current is null ? null : profile.StagingDirectory);
        profile.ServerStagingDirectory = request.ServerStagingDirectory ?? (current is null ? null : profile.ServerStagingDirectory);
        profile.StoragePrefix = request.StoragePrefix ?? (current is null ? null : profile.StoragePrefix);
        if (request.Cron is { } cron && !ScheduleHelper.IsValid(cron))
        {
            errors.Add(("cron", ValidationCodes.InvalidFormat));
        }

        profile.StorageTargets = request.StorageTargets ?? profile.StorageTargets;
        profile.StagingShare = StagingShareEndpoints.Build(request.StagingShare, profile.StagingShare, errors);
        if (request.Password is { Length: > 1024 })
        {
            errors.Add(("password", ValidationCodes.TooLong));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        return profile;
    }

    private static bool PasswordChanged(SourceRequest request)
        => request.Password is not null || request.SecretReferences is { Count: > 0 };

    private static Dictionary<string, string>? PasswordValues(SourceRequest request)
        => request.Password is { Length: > 0 } password ? new(StringComparer.Ordinal) { [PasswordSecret] = password } : null;

    private static void ApplyPassword(ISecretStore secrets, ServerProfile profile, string? password)
    {
        if (password is null)
        {
            return;
        }

        var name = PasswordSecretName(profile);
        if (password.Length == 0)
        {
            secrets.Delete(name);
        }
        else
        {
            secrets.SetString(name, password);
        }
    }

    private static JsonObject Detail(ServerProfile profile, bool passwordChanged, bool targetsChanged = false)
    {
        var detail = new JsonObject
        {
            ["name"] = profile.Name,
            ["engine"] = profile.Engine,
            ["enabled"] = profile.Enabled,
            ["passwordChanged"] = passwordChanged,
        };
        if (targetsChanged)
        {
            detail["storageTargets"] = new JsonArray([.. profile.StorageTargets.Select(t => (JsonNode?)JsonValue.Create(t))]);
        }

        return detail;
    }

    private static bool TargetsChanged(ServerProfile before, ServerProfile after)
        => !before.StorageTargets.SequenceEqual(after.StorageTargets, StringComparer.Ordinal);

    private static async Task RequireKnownTargetsAsync(HttpContext context, SourceRequest request)
    {
        if (request.StorageTargets is not { } requested)
        {
            return;
        }

        var targets = context.RequestServices.GetRequiredService<IStorageTargetRepository>();
        var known = (await targets.ListStoredAsync(context.RequestAborted).ConfigureAwait(false))
            .Select(t => t.Target.Id)
            .ToHashSet(StringComparer.Ordinal);
        var errors = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < requested.Count; i++)
        {
            var targetId = requested[i];
            var field = string.Create(CultureInfo.InvariantCulture, $"storageTargets[{i}]");
            if (string.IsNullOrWhiteSpace(targetId) || !known.Contains(targetId))
            {
                errors.Add((field, SourceCodes.StorageTargetUnknown));
            }
            else if (!seen.Add(targetId))
            {
                errors.Add((field, ValidationCodes.Duplicate));
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }
    }
}

public static class EngineSettingRules
{
    public static IEnumerable<(string Field, string Code)> Validate(
        IReadOnlyList<SettingDescriptor> descriptors,
        IReadOnlyDictionary<string, string> values,
        string prefix,
        bool restoreOnly)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(values);
        if (descriptors.Count == 0)
        {
            yield break;
        }

        foreach (var (key, value) in values)
        {
            var field = prefix + "." + key;
            var descriptor = descriptors.FirstOrDefault(d => string.Equals(d.Name, key, StringComparison.OrdinalIgnoreCase));
            if (descriptor is null || (restoreOnly && !descriptor.RestoreOption))
            {
                yield return (field, ApiCodes.ValueNotAllowed);
                continue;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var text = value.Trim();
            switch (descriptor.Type)
            {
                case SettingType.Boolean when !bool.TryParse(text, out _):
                    yield return (field, ValidationCodes.InvalidFormat);
                    break;
                case SettingType.WholeNumber when !long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number):
                    yield return (field, ValidationCodes.InvalidFormat);
                    break;
                case SettingType.WholeNumber when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                                                  && ((descriptor.Minimum is { } min && number < min) || (descriptor.Maximum is { } max && number > max)):
                    yield return (field, ValidationCodes.OutOfRange);
                    break;
                case SettingType.Choice when !descriptor.AllowedValues.Contains(text, StringComparer.OrdinalIgnoreCase):
                    yield return (field, ValidationCodes.InvalidFormat);
                    break;
            }
        }
    }
}
