using System.Globalization;
using System.Text;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public sealed record ProvisioningPlan(string Account, IReadOnlyList<string> GlobalGrants, IReadOnlyList<(string Schema, string Statement)> SchemaGrants);

public sealed partial class MySqlProvisioner : IEngineProvisioner
{
    public const int MaxPasswordLength = 256;
    public const int MaxMySqlUserLength = 32;
    public const int MaxMariaDbUserLength = 80;
    public const string DefaultHost = "%";
    public const string SchemaPrivileges = "SELECT, SHOW VIEW, TRIGGER, EVENT, LOCK TABLES";
    private const string PasswordParameter = "@password";
    private const string UserParameter = "@user";
    private const string HostParameter = "@host";

    private readonly EngineFlavor _flavor;
    private readonly MySqlCatalog _catalog;
    private readonly ILogger _logger;

    public MySqlProvisioner(EngineFlavor flavor, MySqlCatalog catalog, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        _flavor = flavor;
        _catalog = catalog;
        _logger = logger;
    }

    public async Task<ProvisionResult> EnsureBackupLoginAsync(
        ServerProfile adminConnection,
        TransientCredential adminCredential,
        BackupLoginRequest request,
        IReadOnlyCollection<string> databases,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adminConnection);
        ArgumentNullException.ThrowIfNull(adminCredential);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(databases);

        if (request.IsIntegratedAccount)
        {
            throw new EngineOperationException(
                _flavor.Code(MySqlErrorNames.IntegratedAuthenticationUnsupported),
                "MySQL and MariaDB backup accounts use a password; integrated accounts are not supported.");
        }

        var (user, host) = ParseAccount(request.LoginName);
        if (string.IsNullOrEmpty(request.NewLoginPassword) || request.NewLoginPassword.Length > MaxPasswordLength)
        {
            throw new EngineOperationException(
                EngineErrorCodes.ProvisioningPasswordRequired,
                $"Creating a backup account requires a password of 1 to {MaxPasswordLength} characters.");
        }

        var settings = MySqlSettings.From(adminConnection);
        var connection = await _catalog.Connections.OpenAsync(adminConnection, adminCredential, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var facts = await MySqlCatalog.ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            _catalog.EnsureProduct(facts);
            var partialRevokes = false;
            if (!_flavor.IsMariaDb)
            {
                var value = await MySqlCatalog.ScalarAsync(connection, "SELECT @@GLOBAL.partial_revokes", cancellationToken).ConfigureAwait(false);
                partialRevokes = string.Equals(Convert.ToString(value, CultureInfo.InvariantCulture), "1", StringComparison.Ordinal);
            }
            var plan = Plan(user, host, facts.Version, settings, databases, escapeWildcards: !partialRevokes);
            var created = await EnsureAccountAsync(connection, user, host, plan.Account, request.NewLoginPassword, cancellationToken).ConfigureAwait(false);

            var failed = new List<ProvisionFailure>();
            foreach (var statement in plan.GlobalGrants)
            {
                try
                {
                    await ExecuteAsync(connection, statement, cancellationToken).ConfigureAwait(false);
                }
                catch (MySqlException ex)
                {
                    failed.Add(new ProvisionFailure("*", ex.Message));
                }
            }

            var granted = new List<string>();
            foreach (var (schema, statement) in plan.SchemaGrants)
            {
                try
                {
                    await ExecuteAsync(connection, statement, cancellationToken).ConfigureAwait(false);
                    granted.Add(schema);
                }
                catch (MySqlException ex)
                {
                    failed.Add(new ProvisionFailure(schema, ex.Message));
                }
            }

            LogProvisioned(_flavor.EngineId, user, host, created, granted.Count, failed.Count);
            return new ProvisionResult(created, granted, failed);
        }
    }

    public ProvisioningPlan Plan(
        string user,
        string host,
        ServerVersion serverVersion,
        MySqlSettings settings,
        IReadOnlyCollection<string> databases,
        bool escapeWildcards)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(databases);

        var account = MySqlStatements.Account(user, host);
        var global = new List<string>();
        if (_flavor.IsMariaDb)
        {
            global.Add($"GRANT BINLOG MONITOR ON *.* TO {account}");
            global.Add(serverVersion >= new ServerVersion(11, 3, 0)
                ? $"GRANT SHOW CREATE ROUTINE ON *.* TO {account}"
                : $"GRANT SELECT ON `mysql`.`proc` TO {account}");
        }
        else
        {
            global.Add($"GRANT RELOAD, REPLICATION CLIENT ON *.* TO {account}");
            if (serverVersion >= new ServerVersion(8, 0, 20))
            {
                global.Add($"GRANT SHOW_ROUTINE ON *.* TO {account}");
            }
        }

        if (settings.BackupGlobals)
        {
            global.Add($"GRANT SELECT ON `mysql`.* TO {account}");
        }

        if (settings.TrialLoad)
        {
            global.Add($"GRANT ALL PRIVILEGES ON {MySqlStatements.QuoteIdentifier(EscapeGrantPattern(MySqlBackupService.ScratchPrefix, true) + "%")}.* TO {account}");
        }

        var schemas = databases
            .Where(d => !string.IsNullOrWhiteSpace(d) && d != ArtifactNames.GlobalsUnitName)
            .Distinct(StringComparer.Ordinal)
            .Select(d => (d, $"GRANT {SchemaPrivileges} ON {MySqlStatements.QuoteIdentifier(EscapeGrantPattern(d, escapeWildcards))}.* TO {account}"))
            .ToList();
        return new ProvisioningPlan(account, global, schemas);
    }

    public (string User, string Host) ParseAccount(string? login)
    {
        var text = login?.Trim() ?? "";
        var at = text.LastIndexOf('@');
        var user = at > 0 ? text[..at] : text;
        var host = at > 0 ? text[(at + 1)..] : DefaultHost;
        var maxUser = _flavor.IsMariaDb ? MaxMariaDbUserLength : MaxMySqlUserLength;
        if (user.Length == 0 || user.Length > maxUser || host.Length == 0 || host.Length > 255
            || user.Any(char.IsControl) || host.Any(char.IsControl))
        {
            throw new EngineOperationException(
                _flavor.Code(MySqlErrorNames.InvalidName),
                $"'{text}' is not a valid account name; use user or user@host with a user name of at most {maxUser} characters.");
        }

        return (user, host);
    }

    public static string EscapeGrantPattern(string schema, bool escapeWildcards)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!escapeWildcards)
        {
            return schema;
        }

        var text = new StringBuilder(schema.Length);
        foreach (var ch in schema)
        {
            if (ch is '_' or '%' or '\\')
            {
                text.Append('\\');
            }

            text.Append(ch);
        }

        return text.ToString();
    }

    private static async Task<bool> EnsureAccountAsync(
        MySqlConnection connection,
        string user,
        string host,
        string account,
        string password,
        CancellationToken cancellationToken)
    {
        var exists = new MySqlCommand("SELECT COUNT(*) FROM mysql.user WHERE User = " + UserParameter + " AND Host = " + HostParameter, connection);
        await using (exists.ConfigureAwait(false))
        {
            exists.Parameters.AddWithValue(UserParameter, user);
            exists.Parameters.AddWithValue(HostParameter, host);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0)
            {
                return false;
            }
        }

        var create = new MySqlCommand($"CREATE USER {account} IDENTIFIED BY {PasswordParameter}", connection);
        await using (create.ConfigureAwait(false))
        {
            create.Parameters.AddWithValue(PasswordParameter, password);
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var command = new MySqlCommand(sql, connection);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{Engine}: backup account {User}@{Host}: created {Created}, granted on {Granted} schema(s), failed {Failed}.")]
    private partial void LogProvisioned(string engine, string user, string host, bool created, int granted, int failed);
}
