using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public sealed class ConnectionCredential
{
    public ConnectionCredential(string userName, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        ArgumentNullException.ThrowIfNull(password);
        UserName = userName;
        Password = password;
    }

    public string UserName { get; }

    public string Password { get; }

    public override string ToString() => $"{nameof(ConnectionCredential)} {{ UserName = {UserName}, Password = *** }}";
}

public sealed record ConnectionTarget(
    ConnectionTransport Transport,
    string Host,
    int Port,
    string? SocketPath,
    TlsMode TlsMode,
    string? TlsCaPath,
    bool AllowPublicKeyRetrieval,
    int ConnectTimeoutSeconds);

public sealed class MySqlConnectionFactory
{
    public const int DefaultPort = 3306;

    private readonly ISecretStore? _secrets;

    public MySqlConnectionFactory(ISecretStore? secrets = null)
    {
        _secrets = secrets;
    }

    public static ConnectionTarget TargetOf(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var settings = MySqlSettings.From(server);
        var connection = server.Connection;
        if (settings.Transport == ConnectionTransport.Tcp && string.IsNullOrWhiteSpace(connection.Host))
        {
            throw new EngineOperationException(EngineErrorCodes.InvalidSetting, "The server profile has no host name.");
        }

        return new ConnectionTarget(
            settings.Transport,
            string.IsNullOrWhiteSpace(connection.Host) ? "localhost" : connection.Host.Trim(),
            connection.Port ?? DefaultPort,
            settings.SocketPath,
            settings.TlsMode,
            settings.TlsCaPath,
            settings.AllowPublicKeyRetrieval,
            Math.Max(1, connection.ConnectTimeoutSeconds));
    }

    public ConnectionCredential CredentialFor(ServerProfile server, TransientCredential? credential = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (credential is not null)
        {
            if (credential.IntegratedAuthentication)
            {
                throw new EngineOperationException(
                    DiagnosticCodes.Of(server, MySqlErrorNames.IntegratedAuthenticationUnsupported),
                    "MySQL and MariaDB sources need a user name and password; integrated authentication is not supported.");
            }

            return new ConnectionCredential(credential.UserName!, credential.Password ?? "");
        }

        if (string.IsNullOrWhiteSpace(server.Connection.UserName))
        {
            throw new EngineOperationException(EngineErrorCodes.InvalidSetting, "The server profile has no user name.");
        }

        return new ConnectionCredential(server.Connection.UserName.Trim(), ResolvePassword(server));
    }

    public MySqlConnectionStringBuilder Describe(
        ServerProfile server,
        TransientCredential? credential = null,
        string? database = null)
    {
        var target = TargetOf(server);
        var settings = MySqlSettings.From(server);
        var login = CredentialFor(server, credential);
        var builder = new MySqlConnectionStringBuilder
        {
            UserID = login.UserName,
            Password = login.Password,
            ConnectionTimeout = (uint)target.ConnectTimeoutSeconds,
            DefaultCommandTimeout = (uint)settings.CommandTimeoutSeconds,
            SslMode = SslModeOf(target.TlsMode),
            AllowPublicKeyRetrieval = target.AllowPublicKeyRetrieval,
            Pooling = false,
            ApplicationName = ProductInfo.Name,
            PersistSecurityInfo = false,
            AllowUserVariables = true,
            AllowZeroDateTime = true,
            ConvertZeroDateTime = false,
        };

        if (target.TlsCaPath is not null)
        {
            builder.SslCa = target.TlsCaPath;
        }

        switch (target.Transport)
        {
            case ConnectionTransport.Socket:
                builder.ConnectionProtocol = MySqlConnectionProtocol.UnixSocket;
                builder.Server = target.SocketPath;
                break;
            case ConnectionTransport.Pipe:
                builder.ConnectionProtocol = MySqlConnectionProtocol.NamedPipe;
                builder.Server = target.Host;
                builder.PipeName = target.SocketPath;
                break;
            default:
                builder.ConnectionProtocol = MySqlConnectionProtocol.Sockets;
                builder.Server = target.Host;
                builder.Port = (uint)target.Port;
                break;
        }

        if (!string.IsNullOrEmpty(database))
        {
            builder.Database = database;
        }

        return builder;
    }

    public async Task<MySqlConnection> OpenAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        string? database = null,
        CancellationToken cancellationToken = default)
    {
        var connection = new MySqlConnection(Describe(server, credential, database).ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex) when (ConnectionErrorName(ex) is { } name && !cancellationToken.IsCancellationRequested)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw new EngineOperationException(DiagnosticCodes.Of(server, name), ex.Message, ex);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static string? ConnectionErrorName(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            MySqlException { ErrorCode: MySqlErrorCode.AccessDenied } => MySqlErrorNames.AuthenticationFailed,
            MySqlException { ErrorCode: MySqlErrorCode.UnableToConnectToHost } when HasTlsCause(exception) => MySqlErrorNames.TlsFailed,
            MySqlException { ErrorCode: MySqlErrorCode.UnableToConnectToHost } => MySqlErrorNames.ServerUnreachable,
            MySqlException when HasTlsCause(exception) => MySqlErrorNames.TlsFailed,
            MySqlException { ErrorCode: MySqlErrorCode.DatabaseAccessDenied } => MySqlErrorNames.PrivilegeMissing,
            MySqlException { ErrorCode: MySqlErrorCode.UnknownDatabase } => MySqlErrorNames.SchemaNotFound,
            MySqlException => MySqlErrorNames.ServerUnreachable,
            _ => null,
        };
    }

    private static bool HasTlsCause(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is System.Security.Authentication.AuthenticationException
                || current.Message.Contains("public key", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string PasswordSecretNameFor(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return string.IsNullOrWhiteSpace(server.Connection.PasswordSecretName)
            ? server.DefaultPasswordSecretName
            : server.Connection.PasswordSecretName.Trim();
    }

    public static MySqlSslMode SslModeOf(TlsMode mode) => mode switch
    {
        TlsMode.None => MySqlSslMode.None,
        TlsMode.Required => MySqlSslMode.Required,
        TlsMode.VerifyCa => MySqlSslMode.VerifyCA,
        TlsMode.VerifyFull => MySqlSslMode.VerifyFull,
        _ => MySqlSslMode.Preferred,
    };

    private string ResolvePassword(ServerProfile server)
    {
        var secretName = PasswordSecretNameFor(server);
        if (_secrets is null)
        {
            throw new EngineOperationException(
                EngineErrorCodes.PasswordUnavailable,
                $"No secret store is available to read the database password secret '{secretName}'.");
        }

        return _secrets.GetString(secretName)
               ?? throw new EngineOperationException(
                   EngineErrorCodes.PasswordUnavailable,
                   $"The database password secret '{secretName}' does not exist.");
    }
}

internal static class DiagnosticCodes
{
    public static string Of(ServerProfile server, string name)
        => string.Equals(server.Engine, MariaDbEngine.EngineId, StringComparison.OrdinalIgnoreCase)
            ? EngineFlavor.MariaDb.Code(name)
            : EngineFlavor.MySql.Code(name);
}
