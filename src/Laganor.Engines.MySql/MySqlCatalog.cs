using System.Diagnostics;
using System.Globalization;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public sealed class MySqlCatalog : IEngineCatalog
{
    private readonly EngineFlavor _flavor;
    private readonly MySqlConnectionFactory _connections;

    public MySqlCatalog(EngineFlavor flavor, MySqlConnectionFactory connections)
    {
        ArgumentNullException.ThrowIfNull(flavor);
        ArgumentNullException.ThrowIfNull(connections);
        _flavor = flavor;
        _connections = connections;
    }

    public EngineFlavor Flavor => _flavor;

    public MySqlConnectionFactory Connections => _connections;

    public async Task<ConnectionTestResult> TestConnectionAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var facts = await GetFactsAsync(server, credential, cancellationToken).ConfigureAwait(false);
            var mismatch = ProductProblem(facts);
            return new ConnectionTestResult(
                mismatch is null,
                facts.VersionText,
                facts.ProductDisplayName,
                mismatch?.Message,
                Stopwatch.GetElapsedTime(started))
            {
                ProductName = facts.ProductDisplayName,
                LoginName = facts.CurrentUser,
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, ErrorDetail: ex.Message, Elapsed: Stopwatch.GetElapsedTime(started));
        }
    }

    public async Task<EngineEnvironment> GetEnvironmentAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var facts = await GetFactsAsync(server, credential, cancellationToken).ConfigureAwait(false);
        EnsureProduct(facts);
        return ToEnvironment(facts);
    }

    public EngineEnvironment ToEnvironment(ServerFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [_flavor.Key("product")] = facts.ProductDisplayName,
            [_flavor.Key("readOnly")] = Format(facts.ReadOnly),
            [_flavor.Key("binaryLog")] = Format(facts.BinaryLogEnabled),
            [_flavor.Key("maxAllowedPacket")] = facts.MaxAllowedPacket.ToString(CultureInfo.InvariantCulture),
            [_flavor.Key("tls")] = string.IsNullOrEmpty(facts.TlsVersion) ? "off" : facts.TlsVersion,
            [_flavor.Key("replica")] = facts.IsReplica is { } replica ? Format(replica) : "unknown",
        };
        if (facts.GtidMode is not null)
        {
            details[_flavor.Key("gtidMode")] = facts.GtidMode;
        }

        if (facts.BinaryLogFormat is not null)
        {
            details[_flavor.Key("binaryLogFormat")] = facts.BinaryLogFormat;
        }

        if (facts.ManagedService is not null)
        {
            details[_flavor.Key("managedService")] = facts.ManagedService;
        }

        return new EngineEnvironment
        {
            ProductVersion = facts.VersionText,
            Edition = facts.ProductDisplayName,
            MachineName = facts.HostName,
            LoginName = facts.CurrentUser,
            IsAdministrator = facts.Grants.HasGlobal(Privileges.Super) || facts.Grants.HasGlobal(Privileges.All),
            Details = details,
        };
    }

    public async Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var facts = await ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
            EnsureProduct(facts);
            var schemas = await ReadSchemasAsync(connection, cancellationToken).ConfigureAwait(false);
            var units = schemas
                .Select(s => new DatabaseInfo(s.Name, s.SizeBytes, IsOnline: true, s.IsSystem))
                .ToList();
            if (MySqlSettings.From(server).BackupGlobals)
            {
                units.Add(new DatabaseInfo(ArtifactNames.GlobalsUnitName, 0, IsOnline: true, IsSystem: false) { Unit = BackupUnit.Globals });
            }

            return units;
        }
    }

    public async Task<IReadOnlyList<SchemaInfo>> ListSchemasAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            EnsureProduct(await ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false));
            return await ReadSchemasAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ServerFacts> GetFactsAsync(
        ServerProfile server,
        TransientCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connections.OpenAsync(server, credential, cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await ReadFactsAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<SchemaDetails?> GetSchemaDetailsAsync(
        MySqlConnection connection,
        string schema,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrEmpty(schema);

        var info = (await ReadSchemasAsync(connection, cancellationToken, schema).ConfigureAwait(false)).FirstOrDefault();
        if (info is null)
        {
            return null;
        }

        var nonTransactional = new List<NonTransactionalTable>();
        var views = 0;
        long largestRow = 0;
        var tables = new MySqlCommand(MySqlStatements.SchemaTables, connection);
        await using (tables.ConfigureAwait(false))
        {
            tables.Parameters.AddWithValue(MySqlStatements.SchemaParameter, schema);
            var reader = await tables.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var name = reader.GetString(0);
                    var engine = reader.IsDBNull(1) ? null : reader.GetString(1);
                    var type = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    if (type.Equals("VIEW", StringComparison.OrdinalIgnoreCase) || type.Equals("SYSTEM VIEW", StringComparison.OrdinalIgnoreCase))
                    {
                        views++;
                        continue;
                    }

                    if (!StorageEngines.IsSnapshotConsistent(engine))
                    {
                        nonTransactional.Add(new NonTransactionalTable(name, engine!));
                    }

                    if (!reader.IsDBNull(3))
                    {
                        largestRow = Math.Max(largestRow, Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture));
                    }
                }
            }
        }

        int routines = 0, hidden = 0;
        var routineCommand = new MySqlCommand(MySqlStatements.SchemaRoutines, connection);
        await using (routineCommand.ConfigureAwait(false))
        {
            routineCommand.Parameters.AddWithValue(MySqlStatements.SchemaParameter, schema);
            var reader = await routineCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    routines = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                    hidden = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
                }
            }
        }

        return new SchemaDetails(info, nonTransactional, views, routines, hidden, largestRow);
    }

    public static async Task<ServerFacts> ReadFactsAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        string version, comment, user, host;
        bool readOnly, logBin;
        long maxPacket;
        var basics = new MySqlCommand(MySqlStatements.Basics, connection);
        await using (basics.ConfigureAwait(false))
        {
            var reader = await basics.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                version = StringAt(reader, 0) ?? "";
                comment = StringAt(reader, 1) ?? "";
                user = StringAt(reader, 2) ?? "";
                host = StringAt(reader, 3) ?? "";
                readOnly = BoolAt(reader, 4);
                maxPacket = reader.IsDBNull(5) ? 0 : Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture);
                logBin = BoolAt(reader, 6);
            }
        }

        var variables = await ReadPairsAsync(connection, MySqlStatements.Variables, cancellationToken).ConfigureAwait(false);
        var status = await ReadPairsAsync(connection, MySqlStatements.TlsStatus, cancellationToken).ConfigureAwait(false);
        var columnStatistics = Convert.ToInt64(await ScalarAsync(connection, MySqlStatements.ColumnStatisticsTable, cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
        var product = ServerProducts.Identify(version, comment);
        var parsed = ServerVersion.TryParse(version, out var serverVersion) ? serverVersion : default;
        var grants = await ReadGrantsAsync(connection, product, cancellationToken).ConfigureAwait(false);

        var facts = new ServerFacts
        {
            Product = product,
            Version = parsed,
            VersionText = version,
            VersionComment = comment,
            CurrentUser = user,
            HostName = host,
            ReadOnly = readOnly,
            SuperReadOnly = IsOn(variables.GetValueOrDefault("super_read_only")),
            BinaryLogEnabled = logBin,
            BinaryLogFormat = variables.GetValueOrDefault("binlog_format"),
            GtidMode = variables.GetValueOrDefault("gtid_mode"),
            GtidBinlogPos = variables.GetValueOrDefault("gtid_binlog_pos"),
            MaxAllowedPacket = maxPacket,
            ManagedService = ManagedServiceOf(variables),
            HasColumnStatistics = columnStatistics,
            TlsVersion = status.GetValueOrDefault("Ssl_version") is { Length: > 0 } tls ? tls : null,
            Grants = grants ?? new GrantSet(),
            GrantsKnown = grants is not null,
        };

        var replica = await TryIsReplicaAsync(connection, cancellationToken).ConfigureAwait(false);
        var binlogReadable = logBin && await TryReadBinaryLogStatusAsync(connection, facts, cancellationToken).ConfigureAwait(false) is not null;
        return facts with { IsReplica = replica, CanReadBinaryLogStatus = binlogReadable };
    }

    public static async Task<BinaryLogStatus?> TryReadBinaryLogStatusAsync(MySqlConnection connection, ServerFacts facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(facts);

        var statements = facts.Product == ServerProduct.MariaDb
            ? new[] { MySqlStatements.BinlogStatus, MySqlStatements.MasterStatus }
            : facts.Version >= new ServerVersion(8, 2, 0)
                ? [MySqlStatements.BinaryLogStatus, MySqlStatements.MasterStatus]
                : [MySqlStatements.MasterStatus];
        foreach (var statement in statements)
        {
            try
            {
                string? file = null;
                long position = 0;
                string? gtid = null;
                var command = new MySqlCommand(statement, connection);
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            file = StringAt(reader, 0);
                            position = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                            if (reader.FieldCount > 4 && !reader.IsDBNull(4))
                            {
                                gtid = reader.GetString(4).Replace("\n", "", StringComparison.Ordinal);
                            }
                        }
                    }
                }

                if (file is null)
                {
                    return null;
                }

                string? gtidBinlogPos = null;
                if (facts.Product == ServerProduct.MariaDb)
                {
                    gtidBinlogPos = await ScalarAsync(connection, MySqlStatements.GtidBinlogPos, cancellationToken).ConfigureAwait(false) as string;
                }

                return new BinaryLogStatus(file, position, string.IsNullOrEmpty(gtid) ? null : gtid, gtidBinlogPos);
            }
            catch (MySqlException)
            {
                continue;
            }
        }

        return null;
    }

    public EngineProblem? ProductProblem(ServerFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!_flavor.Accepts(facts.Product))
        {
            var expected = _flavor.IsMariaDb ? MariaDbEngine.EngineId : MySqlEngine.EngineId;
            var actual = facts.Product == ServerProduct.MariaDb ? MariaDbEngine.EngineId : MySqlEngine.EngineId;
            return new EngineProblem(
                _flavor.Code(MySqlErrorNames.ServerProductMismatch),
                $"{_flavor.Code(MySqlErrorNames.ServerProductMismatch)}: the server is {facts.ProductDisplayName} {facts.VersionText}, but this source uses the '{expected}' engine; use the '{actual}' engine for this server.");
        }

        return null;
    }

    public void EnsureProduct(ServerFacts facts)
    {
        if (ProductProblem(facts) is { } problem)
        {
            throw problem.ToEngineException();
        }
    }

    public void EnsureSupportedVersion(ServerFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Version < _flavor.MinimumServerVersion)
        {
            throw new EngineOperationException(
                _flavor.Code(MySqlErrorNames.ServerVersionUnsupported),
                $"{facts.ProductDisplayName} {facts.VersionText} is older than {_flavor.MinimumServerVersion}, the oldest version the '{_flavor.EngineId}' engine supports.");
        }
    }

    internal static string? ManagedServiceOf(IReadOnlyDictionary<string, string> variables)
    {
        if (variables.Keys.Any(k => k.StartsWith("aurora_", StringComparison.OrdinalIgnoreCase)))
        {
            return "Amazon Aurora";
        }

        if (variables.Keys.Any(k => k.StartsWith("rds_", StringComparison.OrdinalIgnoreCase))
            || (variables.GetValueOrDefault("basedir") ?? "").StartsWith("/rdsdbbin", StringComparison.Ordinal))
        {
            return "Amazon RDS";
        }

        if (variables.Keys.Any(k => k.StartsWith("azure_", StringComparison.OrdinalIgnoreCase)))
        {
            return "Azure Database";
        }

        return variables.Keys.Any(k => k.StartsWith("cloudsql_", StringComparison.OrdinalIgnoreCase))
            ? "Google Cloud SQL"
            : null;
    }

    private static async Task<List<SchemaInfo>> ReadSchemasAsync(MySqlConnection connection, CancellationToken cancellationToken, string? only = null)
    {
        var schemas = new List<SchemaInfo>();
        var command = new MySqlCommand(only is null ? MySqlStatements.Schemas : MySqlStatements.OneSchema, connection);
        await using (command.ConfigureAwait(false))
        {
            if (only is not null)
            {
                command.Parameters.AddWithValue(MySqlStatements.SchemaParameter, only);
            }

            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var name = reader.GetString(0);
                    var engines = StringAt(reader, 5) is { Length: > 0 } list
                        ? list.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        : [];
                    schemas.Add(new SchemaInfo(
                        name,
                        reader.IsDBNull(3) ? 0 : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
                        StringAt(reader, 1),
                        StringAt(reader, 2),
                        Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                        engines,
                        EngineFlavor.IsSystemSchema(name)));
                }
            }
        }

        return [.. schemas
            .OrderBy(s => s.IsSystem)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static async Task<GrantSet?> ReadGrantsAsync(MySqlConnection connection, ServerProduct product, CancellationToken cancellationToken)
    {
        try
        {
            var statements = await ReadColumnAsync(connection, MySqlStatements.ShowGrants, cancellationToken).ConfigureAwait(false);
            var role = await ScalarAsync(connection, MySqlStatements.CurrentRole, cancellationToken).ConfigureAwait(false) as string;
            if (!string.IsNullOrWhiteSpace(role) && !role.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var expanded = product == ServerProduct.MariaDb
                        ? MySqlStatements.ShowGrantsFor(MySqlStatements.QuoteIdentifier(role))
                        : MySqlStatements.ShowGrantsUsing(role);
                    statements.AddRange(await ReadColumnAsync(connection, expanded, cancellationToken).ConfigureAwait(false));
                }
                catch (MySqlException ex)
                {
                    _ = ex;
                }
            }

            return GrantSet.Parse(statements);
        }
        catch (MySqlException)
        {
            return null;
        }
    }

    private static async Task<bool?> TryIsReplicaAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        foreach (var statement in new[] { MySqlStatements.ReplicaStatus, MySqlStatements.SlaveStatus })
        {
            try
            {
                var command = new MySqlCommand(statement, connection);
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (MySqlException)
            {
                continue;
            }
        }

        return null;
    }

    internal static async Task<List<string>> ReadColumnAsync(MySqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var values = new List<string>();
        var command = new MySqlCommand(sql, connection);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!reader.IsDBNull(0))
                    {
                        values.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "");
                    }
                }
            }
        }

        return values;
    }

    internal static async Task<object?> ScalarAsync(MySqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var command = new MySqlCommand(sql, connection);
        await using (command.ConfigureAwait(false))
        {
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is DBNull ? null : value;
        }
    }

    private static async Task<Dictionary<string, string>> ReadPairsAsync(MySqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var command = new MySqlCommand(sql, connection);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    values[reader.GetString(0)] = reader.IsDBNull(1) ? "" : Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture) ?? "";
                }
            }
        }

        return values;
    }

    private static string? StringAt(MySqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static bool BoolAt(MySqlDataReader reader, int ordinal)
        => !reader.IsDBNull(ordinal) && IsOn(Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture));

    private static bool IsOn(string? value)
        => value is not null && (value == "1" || value.Equals("ON", StringComparison.OrdinalIgnoreCase) || value.Equals("TRUE", StringComparison.OrdinalIgnoreCase));

    private static string Format(bool value) => value ? "true" : "false";
}

public sealed record EngineProblem(string Code, string Message)
{
    public EngineOperationException ToEngineException() => new(Code, Message);
}
