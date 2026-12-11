using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace Laganor.Engines.MySql;

public enum AccountKind
{
    User,
    Role,
}

public sealed record AccountEntry(string User, string? Host, AccountKind Kind)
{
    public string Display => Host is null ? User : $"{User}@{Host}";
}

public sealed record AccountStatements(AccountEntry Account, string? Create, IReadOnlyList<string> Grants, IReadOnlyList<string> Defaults);

public sealed record AccountsDocument(string EngineId, IReadOnlyList<AccountStatements> Accounts, bool Completed);

public static partial class AccountsDump
{
    public const string Header = "-- Laganor accounts and grants";
    public const string CompletionMarker = "-- Laganor accounts dump completed";
    private const string EnginePrefix = "-- Engine: ";
    private const string CreatePrefix = "-- laganor-account ";
    private const string GrantsPrefix = "-- laganor-grants ";
    private const string DefaultsPrefix = "-- laganor-defaults ";
    private const string NoHost = "-";

    public static async Task<IReadOnlyList<AccountStatements>> ReadAsync(
        MySqlConnection connection,
        EngineFlavor flavor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(flavor);

        if (!flavor.IsMariaDb)
        {
            try
            {
                var hex = new MySqlCommand(MySqlStatements.PrintHashesAsHex, connection);
                await using (hex.ConfigureAwait(false))
                {
                    await hex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (MySqlException ex)
            {
                _ = ex;
            }
        }

        var accounts = await ReadAccountNamesAsync(connection, flavor, cancellationToken).ConfigureAwait(false);

        var result = new List<AccountStatements>();
        foreach (var account in accounts.OrderBy(a => a.Kind == AccountKind.Role ? 0 : 1).ThenBy(a => a.User, StringComparer.Ordinal).ThenBy(a => a.Host, StringComparer.Ordinal))
        {
            var quoted = MySqlStatements.Account(account.User, account.Host);
            string create;
            if (flavor.IsMariaDb && account.Kind == AccountKind.Role)
            {
                create = "CREATE ROLE IF NOT EXISTS " + quoted;
            }
            else
            {
                create = (await MySqlCatalog.ScalarAsync(connection, MySqlStatements.ShowCreateUser(quoted), cancellationToken).ConfigureAwait(false) as string) ?? "";
                create = SingleLine(AddIfNotExists(create));
            }

            var defaults = new List<string>();
            var defaultRole = DefaultRoleClause().Match(create);
            if (defaultRole.Success)
            {
                create = (create[..defaultRole.Index] + " " + create[(defaultRole.Index + defaultRole.Length)..]).Trim();
                defaults.Add("ALTER USER " + quoted + " DEFAULT ROLE " + defaultRole.Groups["roles"].Value.Trim().TrimEnd(',').Trim());
            }

            var grants = new List<string>();
            foreach (var line in await MySqlCatalog.ReadColumnAsync(connection, MySqlStatements.ShowGrantsFor(quoted), cancellationToken).ConfigureAwait(false))
            {
                var statement = SingleLine(line);
                if (statement.StartsWith("SET DEFAULT ROLE", StringComparison.OrdinalIgnoreCase))
                {
                    defaults.Add(statement);
                }
                else
                {
                    grants.Add(statement);
                }
            }

            result.Add(new AccountStatements(account, create, grants, defaults));
        }

        return result;
    }

    public static async Task<IReadOnlyList<AccountEntry>> ReadAccountNamesAsync(
        MySqlConnection connection,
        EngineFlavor flavor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(flavor);

        var accounts = new List<AccountEntry>();
        var list = new MySqlCommand(flavor.IsMariaDb ? MySqlStatements.MariaDbAccounts : MySqlStatements.MySqlAccounts, connection);
        await using (list.ConfigureAwait(false))
        {
            var reader = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var user = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "";
                    var host = Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture) ?? "";
                    var isRole = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture) != 0;
                    if (user.Length == 0 || flavor.IsSystemAccount(user, host) || user.Equals("PUBLIC", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    accounts.Add(new AccountEntry(user, flavor.IsMariaDb && isRole ? null : host, isRole ? AccountKind.Role : AccountKind.User));
                }
            }
        }

        return accounts;
    }

    public static string Write(string engineId, string serverDescription, IReadOnlyList<AccountStatements> accounts, DateTimeOffset createdUtc)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        text.Append(EnginePrefix).Append(engineId).Append('\n');
        text.Append("-- Server: ").Append(SingleLine(serverDescription)).Append('\n');
        text.Append("-- Accounts: ").Append(accounts.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append("SET NAMES utf8mb4;\n");
        foreach (var entry in accounts)
        {
            text.Append(CreatePrefix).Append(entry.Account.Kind == AccountKind.Role ? "role " : "user ").Append(Identity(entry.Account)).Append('\n');
            text.Append(entry.Create).Append(";\n");
        }

        foreach (var entry in accounts.Where(e => e.Grants.Count > 0))
        {
            text.Append(GrantsPrefix).Append(Identity(entry.Account)).Append('\n');
            foreach (var grant in entry.Grants)
            {
                text.Append(grant).Append(";\n");
            }
        }

        foreach (var entry in accounts.Where(e => e.Defaults.Count > 0))
        {
            text.Append(DefaultsPrefix).Append(Identity(entry.Account)).Append('\n');
            foreach (var statement in entry.Defaults)
            {
                text.Append(statement).Append(";\n");
            }
        }

        text.Append(CompletionMarker).Append(" on ").Append(createdUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" UTC\n");
        return text.ToString();
    }

    public static bool LooksLikeAccountsDump(ReadOnlySpan<byte> head)
        => head.StartsWith(Encoding.UTF8.GetBytes(Header));

    public static AccountsDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Split('\n');
        if (lines.Length == 0 || !lines[0].TrimEnd('\r').Equals(Header, StringComparison.Ordinal))
        {
            throw new FormatException("The file is not a Laganor accounts and grants dump.");
        }

        var engineId = "";
        var creates = new Dictionary<string, (AccountEntry Account, string? Create)>(StringComparer.Ordinal);
        var grants = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var defaults = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        var completed = false;
        string? section = null;
        string? current = null;
        AccountEntry? pending = null;
        foreach (var raw in lines.Skip(1))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(EnginePrefix, StringComparison.Ordinal))
            {
                engineId = line[EnginePrefix.Length..].Trim();
            }
            else if (line.StartsWith(CompletionMarker, StringComparison.Ordinal))
            {
                completed = true;
            }
            else if (line.StartsWith(CreatePrefix, StringComparison.Ordinal))
            {
                var parts = line[CreatePrefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                pending = FromIdentity(parts[1], parts[2], parts[0] == "role" ? AccountKind.Role : AccountKind.User);
                current = Identity(pending);
                section = "create";
            }
            else if (line.StartsWith(GrantsPrefix, StringComparison.Ordinal))
            {
                current = line[GrantsPrefix.Length..].Trim();
                section = "grants";
            }
            else if (line.StartsWith(DefaultsPrefix, StringComparison.Ordinal))
            {
                current = line[DefaultsPrefix.Length..].Trim();
                section = "defaults";
            }
            else if (line.StartsWith("--", StringComparison.Ordinal) || line.Length == 0 || current is null)
            {
                continue;
            }
            else
            {
                var statement = line.EndsWith(';') ? line[..^1] : line;
                switch (section)
                {
                    case "create" when pending is not null:
                        creates[current] = (pending, statement);
                        order.Add(current);
                        pending = null;
                        break;
                    case "grants":
                        List(grants, current).Add(statement);
                        break;
                    case "defaults":
                        List(defaults, current).Add(statement);
                        break;
                }
            }
        }

        var accounts = order
            .Select(key => new AccountStatements(
                creates[key].Account,
                creates[key].Create,
                grants.GetValueOrDefault(key) ?? [],
                defaults.GetValueOrDefault(key) ?? []))
            .ToList();
        return new AccountsDocument(engineId, accounts, completed);
    }

    public static string AddIfNotExists(string createStatement)
    {
        ArgumentNullException.ThrowIfNull(createStatement);
        var match = CreatePrefixPattern().Match(createStatement);
        return match.Success && !match.Groups["exists"].Success
            ? createStatement[..match.Index] + match.Groups["verb"].Value + " IF NOT EXISTS" + createStatement[(match.Index + match.Length)..]
            : createStatement;
    }

    public static string SingleLine(string statement)
        => (statement ?? "").Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static List<string> List(Dictionary<string, List<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        return list;
    }

    private static string Identity(AccountEntry account)
        => Convert.ToHexString(Encoding.UTF8.GetBytes(account.User)) + " "
           + (account.Host is null ? NoHost : Convert.ToHexString(Encoding.UTF8.GetBytes(account.Host)));

    private static AccountEntry FromIdentity(string user, string host, AccountKind kind)
        => new(
            Encoding.UTF8.GetString(Convert.FromHexString(user)),
            host == NoHost ? null : Encoding.UTF8.GetString(Convert.FromHexString(host)),
            kind);

    [GeneratedRegex(@"^(?<verb>CREATE (?:USER|ROLE))(?<exists> IF NOT EXISTS)?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CreatePrefixPattern();

    [GeneratedRegex(@"\s+DEFAULT ROLE\s+(?<roles>(?:`(?:[^`]|``)*`(?:@`(?:[^`]|``)*`)?\s*,?\s*)+)", RegexOptions.CultureInvariant)]
    private static partial Regex DefaultRoleClause();
}
