using System.Globalization;
using Xunit;

namespace Laganor.Engines.MySql.IntegrationTests;

public static class SampleSchema
{
    public const string Name = "lg_shop";
    public const string City = "\u015fehir";
    public const string Orders = "sipari\u015f";
    public const string CustomerName = "\u00c7a\u011flar \u00d6z\u00fcm \U0001F600";
    public const string Note = "\u0130stanbul \u2013 \u65e5\u672c\u8a9e";
    public const string BinaryHex = "00FF0A0D5C27";
    public const string LegacyTable = "legacy_log";

    public static async Task CreateAsync(ServerFixture fixture, string schema)
    {
        var s = MySqlStatements.QuoteIdentifier(schema);
        var orders = MySqlStatements.QuoteIdentifier(Orders);
        var city = MySqlStatements.QuoteIdentifier(City);
        await fixture.ExecuteAsync($"CREATE DATABASE {s} CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci");
        await fixture.ExecuteAsync(
            $"CREATE TABLE {s}.customers (id INT PRIMARY KEY, name VARCHAR(100) NOT NULL, {city} VARCHAR(50) NULL) ENGINE=InnoDB");
        await fixture.ExecuteAsync(
            $"CREATE TABLE {s}.{orders} (id INT PRIMARY KEY AUTO_INCREMENT, customer_id INT NOT NULL, amount DECIMAL(12,2) NOT NULL, qty INT NOT NULL, "
            + "total DECIMAL(14,2) AS (amount * qty) STORED, note TEXT, payload JSON, data BLOB, created DATETIME(6), flag BIT(1), ratio DOUBLE, "
            + $"CONSTRAINT fk_customer FOREIGN KEY (customer_id) REFERENCES {s}.customers (id)) ENGINE=InnoDB");
        await fixture.ExecuteAsync(
            $"INSERT INTO {s}.customers (id, name, {city}) VALUES (1, '{CustomerName}', 'Bursa'), (2, 'O''Brien', NULL), (3, 'plain', 'Ankara')");
        await fixture.ExecuteAsync(
            $"INSERT INTO {s}.{orders} (customer_id, amount, qty, note, payload, data, created, flag, ratio) VALUES "
            + $"(1, 12.50, 3, '{Note}', '{{\"tags\": [\"a\", \"\u00e7\"], \"n\": 1}}', 0x{BinaryHex}, '2026-12-01 10:11:12.123456', b'1', 0.1), "
            + "(2, 99999.99, 1, 'line1\\nline2\\ttab', NULL, NULL, NULL, b'0', -1.5e10), "
            + "(3, 0.01, 1000, NULL, '[]', X'', '1999-12-31 23:59:59.000001', NULL, NULL)");
        await fixture.ExecuteAsync($"CREATE VIEW {s}.big_orders AS SELECT id, total FROM {s}.{orders} WHERE total > 30");
        await fixture.ExecuteAsync(
            $"CREATE PROCEDURE {s}.add_customer(IN p_id INT, IN p_name VARCHAR(100)) BEGIN INSERT INTO customers (id, name) VALUES (p_id, p_name); END");
        await fixture.ExecuteAsync($"CREATE FUNCTION {s}.double_it(x INT) RETURNS INT DETERMINISTIC RETURN x * 2");
        await fixture.ExecuteAsync($"CREATE TRIGGER {s}.trim_name BEFORE INSERT ON {s}.customers FOR EACH ROW SET NEW.name = TRIM(NEW.name)");
        await fixture.ExecuteAsync($"CREATE EVENT {s}.cleanup ON SCHEDULE EVERY 1 DAY COMMENT 'nightly' DO DELETE FROM {s}.customers WHERE id < 0");
    }

    public static async Task AssertEquivalentAsync(ServerFixture fixture, string original, string restored)
    {
        foreach (var table in new[] { "customers", Orders })
        {
            var expected = await fixture.RowsAsync($"CHECKSUM TABLE {MySqlStatements.QuoteIdentifier(original)}.{MySqlStatements.QuoteIdentifier(table)}");
            var actual = await fixture.RowsAsync($"CHECKSUM TABLE {MySqlStatements.QuoteIdentifier(restored)}.{MySqlStatements.QuoteIdentifier(table)}");
            Assert.Equal(expected[0][1], actual[0][1]);
        }

        var r = MySqlStatements.QuoteIdentifier(restored);
        Assert.Equal(CustomerName, await fixture.ScalarAsync($"SELECT name FROM {r}.customers WHERE id = 1"));
        Assert.Equal("Bursa", await fixture.ScalarAsync($"SELECT {MySqlStatements.QuoteIdentifier(City)} FROM {r}.customers WHERE id = 1"));
        Assert.Equal(BinaryHex, await fixture.ScalarAsync($"SELECT HEX(data) FROM {r}.{MySqlStatements.QuoteIdentifier(Orders)} WHERE customer_id = 1"));
        Assert.Equal(Note, await fixture.ScalarAsync($"SELECT note FROM {r}.{MySqlStatements.QuoteIdentifier(Orders)} WHERE customer_id = 1"));
        Assert.Equal("\u00e7", await fixture.ScalarAsync($"SELECT JSON_UNQUOTE(JSON_EXTRACT(payload, '$.tags[1]')) FROM {r}.{MySqlStatements.QuoteIdentifier(Orders)} WHERE customer_id = 1"));
        Assert.Equal(37.5m, Convert.ToDecimal(await fixture.ScalarAsync($"SELECT total FROM {r}.{MySqlStatements.QuoteIdentifier(Orders)} WHERE customer_id = 1"), CultureInfo.InvariantCulture));
        Assert.Equal(10L, Convert.ToInt64(await fixture.ScalarAsync($"SELECT {r}.double_it(5)"), CultureInfo.InvariantCulture));
        Assert.Equal("utf8mb4_unicode_ci", await fixture.ScalarAsync($"SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = {MySqlStatements.QuoteString(restored)}"));

        Assert.Equal(2L, await CountAsync(fixture, "ROUTINES", "ROUTINE_SCHEMA", restored));
        Assert.Equal(1L, await CountAsync(fixture, "TRIGGERS", "TRIGGER_SCHEMA", restored));
        Assert.Equal(1L, await CountAsync(fixture, "VIEWS", "TABLE_SCHEMA", restored));
        Assert.Equal(1L, await CountAsync(fixture, "REFERENTIAL_CONSTRAINTS", "CONSTRAINT_SCHEMA", restored));
        Assert.Equal("DISABLED", await fixture.ScalarAsync($"SELECT STATUS FROM information_schema.EVENTS WHERE EVENT_SCHEMA = {MySqlStatements.QuoteString(restored)}"));
        Assert.Equal("ENABLED", await fixture.ScalarAsync($"SELECT STATUS FROM information_schema.EVENTS WHERE EVENT_SCHEMA = {MySqlStatements.QuoteString(original)}"));

        await fixture.ExecuteAsync($"CALL {r}.add_customer(10, '  spaced  ')");
        Assert.Equal("spaced", await fixture.ScalarAsync($"SELECT name FROM {r}.customers WHERE id = 10"));
    }

    private static async Task<long> CountAsync(ServerFixture fixture, string view, string column, string schema)
        => Convert.ToInt64(
            await fixture.ScalarAsync($"SELECT COUNT(*) FROM information_schema.{view} WHERE {column} = {MySqlStatements.QuoteString(schema)}"),
            CultureInfo.InvariantCulture);
}
