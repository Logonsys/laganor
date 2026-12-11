using System.Globalization;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Npgsql;

namespace Laganor.Engines.PostgreSql;

public sealed record PostgreSqlConnectionParameters
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string UserName { get; init; }

    public string? Password { get; init; }

    public required string Database { get; init; }

    public required PostgreSqlSslMode SslMode { get; init; }

    public string? RootCertificatePath { get; init; }

    public int ConnectTimeoutSeconds { get; init; }

    public int CommandTimeoutSeconds { get; init; }

    public override string ToString()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{nameof(PostgreSqlConnectionParameters)} {{ Host = {Host}, Port = {Port}, UserName = {UserName}, Database = {Database}, SslMode = {PostgreSqlSettings.FormatSslMode(SslMode)}, Password = {(Password is null ? "null" : "***")} }}");
}

public sealed class PostgreSqlConnectionFactory
{
    private readonly ISecretStore? _secrets;

    public PostgreSqlConnectionFactory(ISecretStore? secrets = null)
    {
        _secrets = secrets;
    }

    public PostgreSqlConnectionParameters Describe(
        ServerProfile server,
        TransientCredential? credential = null,
        string? database = null)
    {
        ArgumentNullException.ThrowIfNull(server);

        var connection = server.Connection;
        if (string.IsNullOrWhiteSpace(connection.Host))
        {
            throw new ArgumentException("The server profile has no PostgreSQL host.", nameof(server));
        }

        var settings = PostgreSqlSettings.From(server);
        string userName;
        string? password;
        if (credential is not null && !credential.IntegratedAuthentication)
        {
            userName = credential.UserName!;
            password = credential.Password;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(connection.UserName))
            {
                throw new ArgumentException("The server profile has no PostgreSQL user name.", nameof(server));
            }

            userName = connection.UserName.Trim();
            password = credential is { IntegratedAuthentication: true } ? null : ResolvePassword(server);
        }

        return new PostgreSqlConnectionParameters
        {
            Host = connection.Host.Trim(),
            Port = connection.Port ?? PostgreSqlSettings.DefaultPort,
            UserName = userName,
            Password = password,
            Database = string.IsNullOrWhiteSpace(database) ? settings.MaintenanceDatabase : database,
            SslMode = settings.SslMode,
            RootCertificatePath = settings.RootCertificatePath,
            ConnectTimeoutSeconds = connection.ConnectTimeoutSeconds,
            CommandTimeoutSeconds = settings.CommandTimeoutSeconds,
        };
    }

    public static NpgsqlConnectionStringBuilder Build(PostgreSqlConnectionParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = parameters.Host,
            Port = parameters.Port,
            Database = parameters.Database,
            Username = parameters.UserName,
            SslMode = parameters.SslMode switch
            {
                PostgreSqlSslMode.Disable => SslMode.Disable,
                PostgreSqlSslMode.Prefer => SslMode.Prefer,
                PostgreSqlSslMode.Require => SslMode.Require,
                PostgreSqlSslMode.VerifyCa => SslMode.VerifyCA,
                _ => SslMode.VerifyFull,
            },
            Timeout = Math.Clamp(parameters.ConnectTimeoutSeconds, 0, 1024),
            CommandTimeout = parameters.CommandTimeoutSeconds,
            ApplicationName = ProductInfo.Name,
            Pooling = false,
            PersistSecurityInfo = false,
        };
        if (parameters.Password is not null)
        {
            builder.Password = parameters.Password;
        }

        if (parameters.SslMode is PostgreSqlSslMode.VerifyCa or PostgreSqlSslMode.VerifyFull
            && !string.IsNullOrWhiteSpace(parameters.RootCertificatePath))
        {
            builder.RootCertificate = parameters.RootCertificatePath;
        }

        return builder;
    }

    public async Task<NpgsqlConnection> OpenAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        string? database = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = Describe(server, credential, database);
        return await OpenAsync(parameters, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<NpgsqlConnection> OpenAsync(PostgreSqlConnectionParameters parameters, CancellationToken cancellationToken = default)
    {
        var connection = new NpgsqlConnection(Build(parameters).ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw PostgreSqlErrors.Translate(ex);
        }
    }

    public static string PasswordSecretNameFor(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return string.IsNullOrWhiteSpace(server.Connection.PasswordSecretName)
            ? server.DefaultPasswordSecretName
            : server.Connection.PasswordSecretName.Trim();
    }

    private string ResolvePassword(ServerProfile server)
    {
        var secretName = PasswordSecretNameFor(server);
        if (_secrets is null)
        {
            throw new EngineOperationException(
                EngineErrorCodes.PasswordUnavailable,
                $"No secret store is available to read the PostgreSQL password secret '{secretName}'.");
        }

        return _secrets.GetString(secretName)
               ?? throw new EngineOperationException(
                   EngineErrorCodes.PasswordUnavailable,
                   $"The PostgreSQL password secret '{secretName}' does not exist.");
    }
}
