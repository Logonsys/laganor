using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Laganor.Engines.SqlServer;

public sealed class SqlConnectionSettings
{
    internal SqlConnectionSettings(SqlConnectionStringBuilder builder)
    {
        ConnectionString = builder.ConnectionString;
        DataSource = builder.DataSource;
        Database = builder.InitialCatalog;
        IntegratedSecurity = builder.IntegratedSecurity;
        UserId = builder.IntegratedSecurity ? null : builder.UserID;
        Encrypt = builder.Encrypt.ToString();
        TrustServerCertificate = builder.TrustServerCertificate;
        ConnectTimeoutSeconds = builder.ConnectTimeout;
        ApplicationName = builder.ApplicationName;
    }

    public string DataSource { get; }

    public string Database { get; }

    public bool IntegratedSecurity { get; }

    public string? UserId { get; }

    public string Encrypt { get; }

    public bool TrustServerCertificate { get; }

    public int ConnectTimeoutSeconds { get; }

    public string ApplicationName { get; }

    internal string ConnectionString { get; }

    public override string ToString()
    {
        var authentication = IntegratedSecurity ? "Integrated" : $"SqlLogin({UserId})";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{nameof(SqlConnectionSettings)} {{ DataSource = {DataSource}, Database = {Database}, Authentication = {authentication}, Encrypt = {Encrypt}, TrustServerCertificate = {TrustServerCertificate} }}");
    }
}
