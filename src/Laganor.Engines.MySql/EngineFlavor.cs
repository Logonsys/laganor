using Laganor.Core.Diagnostics;

namespace Laganor.Engines.MySql;

public sealed class EngineFlavor
{
    private EngineFlavor(
        string engineId,
        string productName,
        ServerVersion minimumServerVersion,
        IReadOnlyList<string> dumpToolNames,
        IReadOnlyList<string> clientToolNames,
        IReadOnlyList<string> binaryLogToolNames,
        IReadOnlyList<ServerProduct> products,
        IReadOnlyList<string> systemAccounts)
    {
        EngineId = engineId;
        ProductName = productName;
        MinimumServerVersion = minimumServerVersion;
        DumpToolNames = dumpToolNames;
        ClientToolNames = clientToolNames;
        BinaryLogToolNames = binaryLogToolNames;
        Products = products;
        SystemAccounts = systemAccounts;
    }

    public static EngineFlavor MySql { get; } = new(
        MySqlEngine.EngineId,
        "MySQL",
        new ServerVersion(8, 0, 0),
        ["mysqldump"],
        ["mysql"],
        ["mysqlbinlog"],
        [ServerProduct.MySql, ServerProduct.Percona],
        ["mysql.sys@localhost", "mysql.session@localhost", "mysql.infoschema@localhost"]);

    public static EngineFlavor MariaDb { get; } = new(
        MariaDbEngine.EngineId,
        "MariaDB",
        new ServerVersion(10, 6, 0),
        ["mariadb-dump", "mysqldump"],
        ["mariadb", "mysql"],
        ["mariadb-binlog", "mysqlbinlog"],
        [ServerProduct.MariaDb],
        ["mariadb.sys@localhost"]);

    public static IReadOnlyList<string> SystemSchemas { get; } = ["mysql", "sys", "information_schema", "performance_schema"];

    public string EngineId { get; }

    public string ProductName { get; }

    public ServerVersion MinimumServerVersion { get; }

    public IReadOnlyList<string> DumpToolNames { get; }

    public IReadOnlyList<string> ClientToolNames { get; }

    public IReadOnlyList<string> BinaryLogToolNames { get; }

    public IReadOnlyList<string> ToolNames(ToolKind kind) => kind switch
    {
        ToolKind.Dump => DumpToolNames,
        ToolKind.BinaryLog => BinaryLogToolNames,
        _ => ClientToolNames,
    };

    public IReadOnlyList<ServerProduct> Products { get; }

    public IReadOnlyList<string> SystemAccounts { get; }

    public bool IsMariaDb => ReferenceEquals(this, MariaDb);

    public bool Accepts(ServerProduct product) => Products.Contains(product);

    public static bool IsSystemSchema(string schema) => SystemSchemas.Contains(schema, StringComparer.OrdinalIgnoreCase);

    public bool IsSystemAccount(string user, string host)
        => SystemAccounts.Contains($"{user}@{host}", StringComparer.OrdinalIgnoreCase);

    public string Code(string name) => DiagnosticCode.Create(EngineId, name);

    public string Key(string name) => $"{EngineId}.{name}";

    public override string ToString() => EngineId;
}
