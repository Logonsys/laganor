using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Server.Sources;

namespace Laganor.Server.Api;

public sealed class StagingShareRequest
{
    public string? Host { get; set; }

    public int? Port { get; set; }

    public string? Share { get; set; }

    public string? ServerRoot { get; set; }

    public string? Domain { get; set; }

    public string? UserName { get; set; }

    public string? Password { get; set; }

    public bool? RequireEncryption { get; set; }
}

public sealed record StagingShareDto(string Host, int? Port, string Share, string ServerRoot, string Domain, string UserName, bool RequireEncryption, bool PasswordStored, string Address);

public sealed class StagingShareScriptRequest
{
    public string? Mode { get; set; }
}

public sealed record StagingShareScriptDto(string FileName, string Script, IReadOnlyList<string> Steps, StagingShareDto Share);

public sealed record StagingShareTestDto(
    bool Success,
    string? Code,
    string? Text,
    string? Fix,
    string? Dialect,
    bool IsEncrypted,
    bool IsSigned,
    string? Cipher,
    long? FreeBytes);

public static class StagingShareEndpoints
{
    public const string ModeLocalUser = "local-user";
    public const string ModeExistingAccount = "existing-account";
    private const string SecretPrefix = "staging-share-";

    public static void Map(RouteGroupBuilder drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        drafts.MapPost("/{id}/staging-share/test", TestAsync).Returns<StagingShareTestDto>("TestSourceDraftStagingShare");
        drafts.MapPost("/{id}/staging-share/script", ScriptAsync).Returns<StagingShareScriptDto>("CreateSourceDraftStagingShareScript");
    }

    public static string SecretNameFor(string host, string share)
    {
        var name = new StringBuilder(SecretPrefix);
        foreach (var ch in (host.Trim() + "-" + share.Trim()).ToLowerInvariant())
        {
            var next = char.IsAsciiLetterOrDigit(ch) ? ch : '-';
            if (next != '-' || name[^1] != '-')
            {
                name.Append(next);
            }
        }

        var identity = host.Trim().ToLowerInvariant() + "\\" + share.Trim().ToLowerInvariant();
        var suffix = "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..8];
        var text = name.ToString().TrimEnd('-');
        var room = SecretNames.MaxLength - suffix.Length;
        return (text.Length > room ? text[..room].TrimEnd('-') : text) + suffix;
    }

    public static string HostOf(string connectionHost)
    {
        var host = connectionHost.Trim();
        var comma = host.IndexOf(',', StringComparison.Ordinal);
        if (comma >= 0)
        {
            host = host[..comma];
        }

        var slash = host.IndexOf('\\', StringComparison.Ordinal);
        if (slash >= 0)
        {
            host = host[..slash];
        }

        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            host = host[4..];
        }

        return host is "." or "(local)" or "localhost" ? "localhost" : host;
    }

    public static StagingShareSettings? Build(StagingShareRequest? request, StagingShareSettings? current, List<(string, string)> errors)
    {
        if (request is null)
        {
            return current;
        }

        var host = request.Host?.Trim() ?? current?.Host ?? "";
        var share = request.Share?.Trim() ?? current?.Share ?? StagingShareSetup.DefaultShareName;
        if (string.IsNullOrWhiteSpace(host))
        {
            errors.Add(("stagingShare.host", Laganor.Persistence.ValidationCodes.Required));
        }

        if (!StagingShareSettings.IsValidShareName(share))
        {
            errors.Add(("stagingShare.share", Laganor.Persistence.ValidationCodes.InvalidFormat));
        }

        if (request.Port is { } port && (port < 1 || port > 65535))
        {
            errors.Add(("stagingShare.port", Laganor.Persistence.ValidationCodes.OutOfRange));
        }

        return new StagingShareSettings
        {
            Host = host,
            Port = request.Port,
            Share = share,
            ServerRoot = request.ServerRoot?.Trim() ?? current?.ServerRoot ?? StagingShareSetup.DefaultServerRoot,
            Domain = request.Domain?.Trim() ?? current?.Domain ?? "",
            UserName = request.UserName?.Trim() ?? current?.UserName ?? "",
            PasswordSecretName = SecretNameFor(host, share),
            RequireEncryption = request.RequireEncryption ?? current?.RequireEncryption ?? true,
        };
    }

    public static void ApplyPassword(ISecretStore secrets, StagingShareSettings? share, StagingShareRequest? request)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (share is not null && request?.Password is { Length: > 0 } password)
        {
            secrets.SetString(share.PasswordSecretName, password);
        }
    }

    public static StagingShareDto? ToDto(StagingShareSettings? share, ISecretStore secrets)
        => share is null
            ? null
            : new StagingShareDto(share.Host, share.Port, share.Share, share.ServerRoot, share.Domain, share.UserName, share.RequireEncryption, secrets.Exists(share.PasswordSecretName), share.Address);

    public static async Task<StagingShareSettings?> KnownShareAsync(string host, DraftServices services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        var sources = await services.Profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        return sources.Select(s => s.Profile.StagingShare)
            .FirstOrDefault(s => s is not null && string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase) && services.Secrets.Exists(s.PasswordSecretName));
    }

    private static async Task<IResult> TestAsync(HttpContext context, string id, DraftServices services, StagingShares shares)
    {
        var draft = SourceDraftEndpoints.RequireDraft(context, id, services);
        var profile = await SourceDraftEndpoints.ProfileForRunAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        if (profile.StagingShare is null || string.IsNullOrWhiteSpace(profile.ServerStagingDirectory))
        {
            throw ApiException.Validation("stagingShare", Laganor.Persistence.ValidationCodes.Required);
        }

        var map = services.Options.CurrentValue.StagingMapFor(profile, services.Paths);
        var result = await RunTestAsync(shares, map, context.RequestAborted).ConfigureAwait(false);
        await EndpointSupport.AuditAsync(
                context,
                services.Audit,
                "source.staging-share-tested",
                SourceEndpoints.TargetType,
                profile.Id,
                new JsonObject { ["share"] = profile.StagingShare.Address, ["success"] = result.Success, ["code"] = result.Code, ["draft"] = true })
            .ConfigureAwait(false);
        return TypedResults.Ok(result);
    }

    internal static async Task<StagingShareTestDto> RunTestAsync(StagingShares shares, StagingPathMap map, CancellationToken cancellationToken)
    {
        var share = map.Share!;
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PreflightArgumentNames.Share] = share.Address,
            [PreflightArgumentNames.ShareAccount] = string.IsNullOrWhiteSpace(share.Domain) ? share.UserName : share.Domain + @"\" + share.UserName,
            [PreflightArgumentNames.ServerPath] = map.ServerDirectory,
            [PreflightArgumentNames.ShareRoot] = share.ServerRoot,
        };
        try
        {
            var folder = map.ShareFolder;
            var session = await shares.OpenAsync(share, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                if (folder.Length > 0)
                {
                    await session.CreateFolderAsync(folder, cancellationToken).ConfigureAwait(false);
                }

                var probe = map.SharePath("laganor-share-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                var stream = await session.OpenWriteAsync(probe, 0, cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync("laganor"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                }

                await session.DeleteAsync(probe, cancellationToken).ConfigureAwait(false);
                var space = await session.SpaceAsync(folder, cancellationToken).ConfigureAwait(false);
                var connection = session.Connection;
                return new StagingShareTestDto(true, null, null, null, connection.Dialect, connection.IsEncrypted, connection.IsSigned, connection.Cipher, space.FreeBytes);
            }
        }
        catch (Exception exception) when (exception is StagingShareException or InvalidOperationException)
        {
            var code = exception is StagingShareException failure ? failure.Code : StagingShareCodes.FolderOutside;
            return new StagingShareTestDto(false, code, Fill(ApiText.Find(code + ".detail") ?? ApiText.Get(code), values), Fill(ApiText.Find(code + ".fix"), values), null, false, false, null, null);
        }
    }

    private static async Task<IResult> ScriptAsync(HttpContext context, string id, StagingShareScriptRequest? body, DraftServices services)
    {
        var draft = SourceDraftEndpoints.RequireDraft(context, id, services);
        var mode = body?.Mode switch
        {
            null or "" or ModeLocalUser => StagingShareAccountMode.LocalUser,
            ModeExistingAccount => StagingShareAccountMode.ExistingAccount,
            _ => throw ApiException.Validation("mode", Laganor.Persistence.ValidationCodes.InvalidFormat),
        };
        var profile = await SourceDraftEndpoints.ProfileForRunAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var engine = services.Engines.Resolve(profile.Engine);
        EngineEnvironment environment;
        try
        {
            environment = await engine.Catalog.GetEnvironmentAsync(profile, null, context.RequestAborted).ConfigureAwait(false);
        }
        catch (EngineOperationException exception)
        {
            throw new ApiException(StatusCodes.Status409Conflict, exception.Code);
        }

        if (environment.Platform != ServerPlatform.Windows || !environment.Details.TryGetValue(EngineEnvironmentDetails.ServiceName, out var serviceName))
        {
            throw new ApiException(StatusCodes.Status409Conflict, StagingShareCodes.ScriptWindowsOnly);
        }

        if (environment.Details.TryGetValue(EngineEnvironmentDetails.Clustered, out var clustered) && clustered == EngineSettingValues.Format(true))
        {
            throw new ApiException(StatusCodes.Status409Conflict, StagingShareCodes.ClusterUnsupported);
        }

        var current = draft.Profile.StagingShare;
        var host = current?.Host is { Length: > 0 } known ? known : HostOf(profile.Connection.Host);
        var shareName = current?.Share is { Length: > 0 } name ? name : StagingShareSetup.DefaultShareName;
        var root = current?.ServerRoot is { Length: > 0 } existingRoot ? existingRoot : StagingShareSetup.DefaultServerRoot;
        var sourceFolder = string.IsNullOrWhiteSpace(draft.Profile.ServerStagingDirectory)
            ? StagingPathMap.CombineServerPath(root, profile.Id)
            : draft.Profile.ServerStagingDirectory;
        string account;
        string domain;
        string? password = null;
        if (mode == StagingShareAccountMode.LocalUser)
        {
            account = StagingShareSetup.DefaultLocalUser;
            domain = environment.MachineName;
            password = StagingShareScript.NewPassword();
        }
        else
        {
            if (current is null || string.IsNullOrWhiteSpace(current.UserName) || !services.Secrets.Exists(current.PasswordSecretName))
            {
                throw ApiException.Validation("stagingShare.userName", Laganor.Persistence.ValidationCodes.Required);
            }

            domain = current.Domain;
            account = string.IsNullOrWhiteSpace(domain) ? current.UserName : domain + @"\" + current.UserName;
        }

        var setup = new StagingShareSetup
        {
            MachineName = environment.MachineName,
            ServiceName = serviceName,
            ServerRoot = root,
            SourceFolder = sourceFolder,
            ShareName = shareName,
            Mode = mode,
            Account = account,
            Password = password,
            LaganorAddress = environment.Details.TryGetValue(EngineEnvironmentDetails.ClientAddress, out var address) && System.Net.IPAddress.TryParse(address, out _) ? address : null,
            RequireEncryption = current?.RequireEncryption ?? true,
        };
        string script;
        try
        {
            script = StagingShareScript.Render(setup, ScriptText());
        }
        catch (StagingFixException exception)
        {
            throw new ApiException(StatusCodes.Status409Conflict, exception.Code);
        }

        var settings = new StagingShareSettings
        {
            Host = host,
            Port = current?.Port,
            Share = shareName,
            ServerRoot = root,
            Domain = domain,
            UserName = mode == StagingShareAccountMode.LocalUser ? StagingShareSetup.DefaultLocalUser : current!.UserName,
            PasswordSecretName = SecretNameFor(host, shareName),
            RequireEncryption = setup.RequireEncryption,
        };
        if (password is not null)
        {
            services.Secrets.SetString(settings.PasswordSecretName, password);
        }

        draft.Profile.StagingShare = settings;
        draft.Profile.ServerStagingDirectory = sourceFolder;
        draft.Revision++;
        await EndpointSupport.AuditAsync(
                context,
                services.Audit,
                "source.staging-share-script-created",
                SourceEndpoints.TargetType,
                profile.Id,
                new JsonObject { ["machine"] = setup.MachineName, ["share"] = settings.Address, ["account"] = setup.Account, ["mode"] = body?.Mode ?? ModeLocalUser, ["draft"] = true })
            .ConfigureAwait(false);
        return TypedResults.Ok(new StagingShareScriptDto(
            StagingShareScript.FileName(setup.MachineName),
            script,
            StagingShareScript.Steps(setup, ScriptText()),
            ToDto(settings, services.Secrets)!));
    }

    internal static StagingShareScriptText ScriptText() => new()
    {
        Checking = ApiText.Get("staging-share.script.checking"),
        WrongMachine = ApiText.Get("staging-share.script.wrong-machine"),
        ServiceMissing = ApiText.Get("staging-share.script.service-missing"),
        DomainController = ApiText.Get("staging-share.script.domain-controller"),
        ShareTaken = ApiText.Get("staging-share.script.share-taken"),
        PasswordCleared = ApiText.Get("staging-share.script.password-cleared"),
        CreatingUser = ApiText.Get("staging-share.script.creating-user"),
        UsingAccount = ApiText.Get("staging-share.script.using-account"),
        CreatingFolder = ApiText.Get("staging-share.script.creating-folder"),
        Sharing = ApiText.Get("staging-share.script.sharing"),
        EncryptionUnavailable = ApiText.Get("staging-share.script.encryption-unavailable"),
        Firewall = ApiText.Get("staging-share.script.firewall"),
        FirewallSkipped = ApiText.Get("staging-share.script.firewall-skipped"),
        Testing = ApiText.Get("staging-share.script.testing"),
        TestFailed = ApiText.Get("staging-share.script.test-failed"),
        Done = ApiText.Get("staging-share.script.done"),
        Undone = ApiText.Get("staging-share.script.undone"),
    };

    private static string? Fill(string? template, Dictionary<string, string> values)
    {
        if (template is null)
        {
            return null;
        }

        var text = template;
        foreach (var (key, value) in values)
        {
            text = text.Replace("{" + key + "}", value, StringComparison.Ordinal);
        }

        return text;
    }

    private static class PreflightArgumentNames
    {
        public const string Share = Laganor.Core.Preflight.PreflightArguments.Share;
        public const string ShareAccount = Laganor.Core.Preflight.PreflightArguments.ShareAccount;
        public const string ServerPath = Laganor.Core.Preflight.PreflightArguments.ServerPath;
        public const string ShareRoot = Laganor.Core.Preflight.PreflightArguments.ShareRoot;
    }
}
