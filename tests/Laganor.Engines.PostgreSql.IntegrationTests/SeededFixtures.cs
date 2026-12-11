using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

public abstract class SeededPostgreSqlFixture(string image) : PostgreSqlFixture(image)
{
    public const string OwnerRole = "laganor_owner";
    public const string AppDatabase = "laganor_app";
    public const string WeirdDatabase = "Lag\u00e2nor \u00c7a\u011fr\u0131 =\"db";
    public const string Schema = "sch\u00e9ma \u00fc";
    public const string Table = "M\u00fc\u015fteri";
    public const int Rows = 1000;
    public const string CustomerPrefix = "m\u00fc\u015fteri-";
    public const string Filler = "\u011f\u00fc\u015f";

    public static string QualifiedTable => $"{PostgreSqlStatements.QuoteIdentifier(Schema)}.{PostgreSqlStatements.QuoteIdentifier(Table)}";

    public static string QualifiedSchema => PostgreSqlStatements.QuoteIdentifier(Schema);

    public static IReadOnlyList<string> SnapshotQueries { get; } =
    [
        $"SELECT count(*)::text || ':' || sum(id)::text FROM {QualifiedTable}",
        $"SELECT ad::text || '|' || coalesce(notlar, '') FROM {QualifiedTable} WHERE id = 7",
        $"SELECT last_value::text FROM {QualifiedSchema}.invoice_seq",
        $"SELECT count(*)::text FROM {QualifiedSchema}.big_customers",
        $"SELECT {QualifiedSchema}.greet('D\u00fcnya')",
        "SELECT encode(lo_get(blob), 'escape') FROM public.docs WHERE id = 1",
        "SELECT string_agg(extname, ',' ORDER BY extname) FROM pg_extension WHERE extname <> 'plpgsql'",
        $"SELECT string_agg(indexname, ',' ORDER BY indexname) FROM pg_indexes WHERE schemaname = '{Schema}'",
        $"SELECT tableowner FROM pg_tables WHERE schemaname = '{Schema}' AND tablename = '{Table}'",
        $"SELECT nspname FROM pg_namespace WHERE nspname = '{Schema}'",
    ];

    public async Task<IReadOnlyList<string?>> SnapshotAsync(string database)
    {
        var values = new List<string?>();
        foreach (var query in SnapshotQueries)
        {
            values.Add(await ScalarAsync<string>(query, database).ConfigureAwait(false));
        }

        return values;
    }

    public async Task CreateSampleDatabaseAsync(string database)
    {
        await ExecuteAsync($"CREATE DATABASE {PostgreSqlStatements.QuoteIdentifier(database)} OWNER {OwnerRole}").ConfigureAwait(false);
        await ExecuteAsync(
            $"""
            CREATE EXTENSION IF NOT EXISTS citext;
            CREATE SCHEMA {QualifiedSchema} AUTHORIZATION {OwnerRole};
            CREATE TABLE {QualifiedTable} (
                id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                ad citext NOT NULL,
                notlar text,
                created date DEFAULT DATE '2026-01-01');
            CREATE INDEX m_ad_idx ON {QualifiedTable} (ad);
            INSERT INTO {QualifiedTable} (ad, notlar)
                SELECT '{CustomerPrefix}' || g, repeat('{Filler}', g % 5) FROM generate_series(1, {Rows}) g;
            CREATE SEQUENCE {QualifiedSchema}.invoice_seq START 100;
            SELECT setval('{QualifiedSchema}.invoice_seq', 4242);
            CREATE VIEW {QualifiedSchema}.big_customers AS SELECT id, ad FROM {QualifiedTable} WHERE id > {Rows - 10};
            CREATE FUNCTION {QualifiedSchema}.greet(n text) RETURNS text LANGUAGE plpgsql AS $f$ BEGIN RETURN 'Merhaba ' || n; END $f$;
            ALTER TABLE {QualifiedTable} OWNER TO {OwnerRole};
            ALTER SEQUENCE {QualifiedSchema}.invoice_seq OWNER TO {OwnerRole};
            ALTER VIEW {QualifiedSchema}.big_customers OWNER TO {OwnerRole};
            ALTER FUNCTION {QualifiedSchema}.greet(text) OWNER TO {OwnerRole};
            CREATE TABLE public.docs (id int PRIMARY KEY, blob oid);
            INSERT INTO public.docs VALUES (1, lo_from_bytea(0, convert_to('LAG', 'UTF8')));
            """,
            database).ConfigureAwait(false);
    }

    protected override async Task SeedAsync()
    {
        await ExecuteAsync($"CREATE ROLE {OwnerRole} NOLOGIN").ConfigureAwait(false);
        await CreateSampleDatabaseAsync(AppDatabase).ConfigureAwait(false);
        await CreateSampleDatabaseAsync(WeirdDatabase).ConfigureAwait(false);
    }
}

public sealed class Postgres13Fixture() : SeededPostgreSqlFixture(Image13)
{
    public const string Image13 = "postgres:13.23-alpine";
}

public sealed class Postgres19Fixture() : SeededPostgreSqlFixture(Image19)
{
    public const string Image19 = "postgres:19.0-alpine";
}

[CollectionDefinition(Name)]
public sealed class Postgres13Group : ICollectionFixture<Postgres13Fixture>
{
    public const string Name = "PostgreSql13";
}

[CollectionDefinition(Name)]
public sealed class Postgres19Group : ICollectionFixture<Postgres19Fixture>
{
    public const string Name = "PostgreSql19";
}
