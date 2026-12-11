using System.Collections;
using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Platform;
using Laganor.Platform.Credentials;

namespace Laganor.Cli.Remote;

internal sealed class CliEnvironment : IEnvironmentVariables
{
    private readonly IDictionary _values;

    public CliEnvironment(IDictionary values)
    {
        _values = values;
    }

    public string? GetVariable(string name) => _values[name] as string is { Length: > 0 } value ? value : null;
}

internal static class RemoteContext
{
    public const string ProfileOption = "--profile";
    public const string CaFileVariable = "LAGANOR_CA_FILE";

    public static CliProfiles Profiles(CliContext context)
        => new(context.Credentials ?? new UserCredentialStore(new CliEnvironment(context.Environment)));

    public static string? Variable(CliContext context, string name) => new CliEnvironment(context.Environment).GetVariable(name);

    public static ApiConnection Connect(CliContext context, string? profileName)
    {
        var profiles = Profiles(context);
        var environmentToken = EnvironmentToken(context);
        var serverVariable = Variable(context, ApiConnection.ServerVariable);
        if (environmentToken is not null)
        {
            var profile = profileName is null && serverVariable is not null ? null : profiles.Find(profiles.Resolve(profileName, n => Variable(context, n)));
            var server = serverVariable ?? profile?.Server.OriginalString ?? throw new CliFailure(ExitCodes.NotSignedIn, TextKeys.ErrorNoServer);
            return new ApiConnection(ParseServer(server), Variable(context, CaFileVariable) ?? profile?.CaFile, new ApiCredential(environmentToken, null, null), context.Text, context.Handler);
        }

        var name = profiles.Resolve(profileName, n => Variable(context, n));
        var found = profiles.Find(name);
        if (found is null && profileName is null && serverVariable is not null)
        {
            return new ApiConnection(ParseServer(serverVariable), Variable(context, CaFileVariable), null, context.Text, context.Handler);
        }

        if (found is null)
        {
            throw new CliFailure(ExitCodes.NotSignedIn, TextKeys.ErrorNotSignedIn, [name]);
        }
        byte[]? stored;
        try
        {
            stored = profiles.Credential(name);
        }
        catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException)
        {
            throw new CliFailure(ExitCodes.NotSignedIn, TextKeys.ErrorCredentialUnreadable, [name, ex.Message], ex);
        }

        if (stored is null)
        {
            throw new CliFailure(ExitCodes.NotSignedIn, TextKeys.ErrorNotSignedIn, [name]);
        }

        return new ApiConnection(found.Server, found.CaFile, ApiCredential.Parse(stored), context.Text, context.Handler);
    }

    public static Uri ParseServer(string value)
    {
        if (!Uri.TryCreate(value.Contains(Uri.SchemeDelimiter, StringComparison.Ordinal) ? value : "https" + Uri.SchemeDelimiter + value, UriKind.Absolute, out var server))
        {
            throw OptionParser.Usage(TextKeys.ErrorServerAddress, value);
        }

        var normalized = new UriBuilder(server) { Path = "/", Query = "", Fragment = "" }.Uri;
        ApiConnection.RequireSafeAddress(normalized);
        return normalized;
    }

    public static string ReadSecretFile(string path)
    {
        var content = SecretFiles.ReadPassphrase(path);
        return content.Trim();
    }

    private static string? EnvironmentToken(CliContext context)
    {
        if (Variable(context, ApiConnection.TokenFileVariable) is { } file)
        {
            return ReadSecretFile(file);
        }

        return Variable(context, ApiConnection.TokenVariable)?.Trim();
    }

    public static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    public static void Zero(byte[] value) => CryptographicOperations.ZeroMemory(value);
}
