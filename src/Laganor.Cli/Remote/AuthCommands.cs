using System.Net;
using System.Text.Json.Nodes;

namespace Laganor.Cli.Remote;

internal static class LoginCommand
{
    public const string Name = "login";

    private static readonly string[] _valueOptions = ["--server", RemoteContext.ProfileOption, "--ca-file", "--token-file", "--user"];
    private static readonly string[] _flagOptions = ["--recovery-code"];

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, 2, _valueOptions, _flagOptions);
        var profiles = RemoteContext.Profiles(context);
        var name = profiles.Resolve(options.Value(RemoteContext.ProfileOption), n => RemoteContext.Variable(context, n));
        var existing = profiles.Find(name);
        var serverText = options.Value("--server") ?? RemoteContext.Variable(context, ApiConnection.ServerVariable) ?? existing?.Server.OriginalString
            ?? throw OptionParser.Usage(TextKeys.ErrorMissingOption, "--server");
        var server = RemoteContext.ParseServer(serverText);
        var caFile = options.Value("--ca-file") is { } ca ? Path.GetFullPath(ca) : existing?.Server == server ? existing.CaFile : null;

        ApiCredential credential;
        JsonObject user;
        if (options.Value("--user") is { } userName)
        {
            (credential, user) = await SignInAsync(server, caFile, userName, options.Flags.Contains("--recovery-code"), context, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var token = options.Value("--token-file") is { } file
                ? RemoteContext.ReadSecretFile(file)
                : context.Passphrases.Read(context.Text[TextKeys.TokenPrompt]).Trim();
            if (token.Length == 0)
            {
                throw OptionParser.Usage(TextKeys.ErrorTokenEmpty);
            }

            credential = new ApiCredential(token, null, null);
            using var connection = new ApiConnection(server, caFile, credential, context.Text, context.Handler);
            var me = await connection.SendAsync(HttpMethod.Get, ApiConnection.ApiPrefix + "/auth/me", null, null, cancellationToken).ConfigureAwait(false);
            if (me.Status != HttpStatusCode.OK)
            {
                throw ApiConnection.Failure(me);
            }

            var meJson = me.Json() as JsonObject ?? [];
            user = meJson["user"]?.DeepClone() as JsonObject ?? [];
            user["role"] = meJson["effectiveRole"]?.DeepClone();
        }

        var stored = credential.Serialize();
        try
        {
            profiles.Save(
                new CliProfile
                {
                    Name = name,
                    Server = server,
                    CaFile = caFile,
                    Auth = credential.Token is null ? CliAuthKind.Session : CliAuthKind.Token,
                    UserName = (string?)user["userName"],
                    Role = (string?)user["role"],
                    SignedInUtc = TimeProvider.System.GetUtcNow(),
                },
                stored);
        }
        finally
        {
            RemoteContext.Zero(stored);
        }

        context.Out.WriteLine(context.Text.Format(
            credential.Token is null ? TextKeys.SignedInSession : TextKeys.SignedInToken,
            (string?)user["userName"],
            (string?)user["role"],
            server.GetLeftPart(UriPartial.Authority),
            name));
        return ExitCodes.Success;
    }

    private static async Task<(ApiCredential Credential, JsonObject User)> SignInAsync(Uri server, string? caFile, string userName, bool recoveryCode, CliContext context, CancellationToken cancellationToken)
    {
        var password = context.Passphrases.Read(context.Text[TextKeys.PasswordPrompt]);
        using var connection = new ApiConnection(server, caFile, null, context.Text, context.Handler);
        var response = await connection.SendAsync(HttpMethod.Post, ApiConnection.ApiPrefix + "/auth/sign-in", new JsonObject { ["userName"] = userName, ["password"] = password }, null, cancellationToken)
            .ConfigureAwait(false);
        if (response.Status == HttpStatusCode.Accepted)
        {
            var challenge = (string?)response.Json()?["challenge"];
            var code = context.Passphrases.Read(context.Text[recoveryCode ? TextKeys.RecoveryCodePrompt : TextKeys.AuthenticatorCodePrompt]).Trim();
            var body = new JsonObject { ["challenge"] = challenge };
            body[recoveryCode ? "recoveryCode" : "code"] = code;
            response = await connection.SendAsync(HttpMethod.Post, ApiConnection.ApiPrefix + "/auth/sign-in/second-factor", body, null, cancellationToken).ConfigureAwait(false);
        }

        if (response.Status != HttpStatusCode.OK)
        {
            throw ApiConnection.Failure(response);
        }

        var result = response.Json() as JsonObject ?? [];
        var cookie = connection.LastSessionCookie ?? throw new CliFailure(ExitCodes.ServerError, TextKeys.ErrorNoSession);
        return (new ApiCredential(null, cookie, (string?)result["csrfToken"]), result["user"] as JsonObject ?? []);
    }
}

internal static class LogoutCommand
{
    public const string Name = "logout";

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, 2, [RemoteContext.ProfileOption], []);
        var profiles = RemoteContext.Profiles(context);
        var name = profiles.Resolve(options.Value(RemoteContext.ProfileOption), n => RemoteContext.Variable(context, n));
        var profile = profiles.Find(name);
        if (profile?.Auth == CliAuthKind.Session)
        {
            try
            {
                using var connection = RemoteContext.Connect(context, name);
                await connection.SendAsync(HttpMethod.Post, ApiConnection.ApiPrefix + "/auth/sign-out", null, null, cancellationToken).ConfigureAwait(false);
            }
            catch (CliFailure)
            {
            }
        }

        var removed = profiles.Remove(name);
        context.Out.WriteLine(context.Text.Format(
            removed ? (profile?.Auth == CliAuthKind.Token ? TextKeys.SignedOutToken : TextKeys.SignedOut) : TextKeys.SignedOutNothing,
            name));
        return ExitCodes.Success;
    }
}

internal static class StatusCommand
{
    public const string Name = "status";

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        var options = OptionParser.Parse(arguments, 2, [RemoteContext.ProfileOption], []);
        using var connection = RemoteContext.Connect(context, options.Value(RemoteContext.ProfileOption));
        var me = await connection.SendAsync(HttpMethod.Get, ApiConnection.ApiPrefix + "/auth/me", null, null, cancellationToken).ConfigureAwait(false);
        if (me.Status != HttpStatusCode.OK)
        {
            throw ApiConnection.Failure(me);
        }

        var meJson = me.Json() as JsonObject ?? [];
        context.Out.WriteLine(context.Text.Format(
            TextKeys.StatusLine,
            connection.Server.GetLeftPart(UriPartial.Authority),
            (string?)meJson["user"]?["userName"],
            (string?)meJson["effectiveRole"],
            context.Text[(string?)meJson["authenticationMethod"] == "token" ? TextKeys.AuthToken : TextKeys.AuthSession]));
        return ExitCodes.Success;
    }
}

internal static class ProfilesCommand
{
    public const string Name = "profiles";

    public static int Run(IReadOnlyList<string> arguments, CliContext context)
    {
        var profiles = RemoteContext.Profiles(context);
        if (arguments is ["use", var name])
        {
            var document = profiles.Read();
            if (document.Profiles.All(p => p.Name != name))
            {
                throw new CliFailure(ExitCodes.NotSignedIn, TextKeys.ErrorNotSignedIn, [name]);
            }

            profiles.Write(document with { Default = name });
            context.Out.WriteLine(context.Text.Format(TextKeys.ProfileDefault, name));
            return ExitCodes.Success;
        }

        if (arguments.Count > 0)
        {
            throw OptionParser.Usage(TextKeys.ErrorUnexpectedArgument, 2);
        }

        var all = profiles.Read();
        if (all.Profiles.Count == 0)
        {
            context.Out.WriteLine(context.Text[TextKeys.ProfilesEmpty]);
            return ExitCodes.Success;
        }

        var rows = all.Profiles.Select(p => new[]
        {
            (p.Name == all.Default ? "* " : "  ") + p.Name,
            p.Server.GetLeftPart(UriPartial.Authority),
            p.UserName ?? "",
            p.Role ?? "",
            context.Text[p.Auth == CliAuthKind.Token ? TextKeys.AuthToken : TextKeys.AuthSession],
        }).ToList();
        TableWriter.Write(context.Out, [context.Text[TextKeys.ColumnProfile], context.Text[TextKeys.ColumnServer], context.Text[TextKeys.ColumnUser], context.Text[TextKeys.ColumnRole], context.Text[TextKeys.ColumnSignIn]], rows);
        return ExitCodes.Success;
    }
}
