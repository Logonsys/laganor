namespace Laganor.Engines.MySql;

public enum ServerProduct
{
    MySql,
    MariaDb,
    Percona,
}

public static class ServerProducts
{
    public static ServerProduct Identify(string? version, string? versionComment)
    {
        if ((version ?? "").Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
            || (versionComment ?? "").Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
        {
            return ServerProduct.MariaDb;
        }

        return (versionComment ?? "").Contains("Percona", StringComparison.OrdinalIgnoreCase)
            ? ServerProduct.Percona
            : ServerProduct.MySql;
    }

    public static string DisplayName(this ServerProduct product) => product switch
    {
        ServerProduct.MariaDb => "MariaDB",
        ServerProduct.Percona => "Percona Server",
        _ => "MySQL",
    };
}
