using System.Globalization;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Microsoft.Data.SqlClient;

namespace Laganor.Engines.SqlServer;

public sealed class SqlConnectionFactory
{
    public const string MasterDatabase = "master";

    private readonly ISecretStore? _secrets;

    public SqlConnectionFactory(ISecretStore? secrets = null)
    {
        _secrets = secrets;
    }

    public SqlConnectionSettings Describe(
        ServerProfile server,
        TransientCredential? credential = null,
        string database = MasterDatabase)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);

        var connection = server.Connection;
        if (string.IsNullOrWhiteSpace(connection.Host))
        {
            throw new ArgumentException("The server profile has no SQL Server address.", nameof(server));
        }

        var settings = SqlServerSettings.From(server);
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = DataSourceFor(connection),
            InitialCatalog = database,
            Encrypt = settings.Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = settings.TrustServerCertificate,
            ConnectTimeout = connection.ConnectTimeoutSeconds,
            CommandTimeout = settings.CommandTimeoutSeconds,
            ApplicationName = ProductInfo.Name,
            PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock,
            PersistSecurityInfo = false,
        };

        if (credential is not null)
        {
            ApplyCredential(builder, credential.IntegratedAuthentication, credential.UserName, credential.Password);
        }
        else if (settings.IntegratedSecurity)
        {
            ApplyCredential(builder, integratedSecurity: true, userId: null, password: null);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(connection.UserName))
            {
                throw new ArgumentException("The server profile uses SQL authentication but has no user name.", nameof(server));
            }

            ApplyCredential(builder, integratedSecurity: false, connection.UserName.Trim(), ResolvePassword(server));
        }

        return new SqlConnectionSettings(builder);
    }

    public SqlConnection Create(ServerProfile server, TransientCredential? credential = null, string database = MasterDatabase)
        => new(Describe(server, credential, database).ConnectionString);

    public async Task<SqlConnection> OpenAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        string database = MasterDatabase,
        CancellationToken cancellationToken = default)
    {
        var connection = Create(server, credential, database);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static string PasswordSecretNameFor(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return string.IsNullOrWhiteSpace(server.Connection.PasswordSecretName)
            ? server.DefaultPasswordSecretName
            : server.Connection.PasswordSecretName.Trim();
    }

    public static string DataSourceFor(ConnectionOptions connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var host = connection.Host.Trim();
        return connection.Port is { } port
            ? string.Create(CultureInfo.InvariantCulture, $"{host},{port}")
            : host;
    }

    private string ResolvePassword(ServerProfile server)
    {
        var secretName = PasswordSecretNameFor(server);
        if (_secrets is null)
        {
            throw new EngineOperationException(
                EngineErrorCodes.PasswordUnavailable,
                $"No secret store is available to read the SQL password secret '{secretName}'.");
        }

        return _secrets.GetString(secretName)
               ?? throw new EngineOperationException(
                   EngineErrorCodes.PasswordUnavailable,
                   $"The SQL password secret '{secretName}' does not exist.");
    }

    private static void ApplyCredential(SqlConnectionStringBuilder builder, bool integratedSecurity, string? userId, string? password)
    {
        builder.IntegratedSecurity = integratedSecurity;
        if (!integratedSecurity)
        {
            builder.UserID = userId ?? "";
            builder.Password = password ?? "";
        }
    }
}
