using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace OperationsLab.Infrastructure.SqlServer;

public interface ISqlSession : IAsyncDisposable
{
    Task<DbDataReader> ReadAsync(SqlCommand command, CancellationToken ct);
}

public interface ISqlConnectionFactory
{
    Task<ISqlSession> OpenAsync(SqlServerSettings settings, string? password, string initialCatalog, CancellationToken ct);
}

public sealed class ConnectionFactory : ISqlConnectionFactory
{
    public static SqlConnection CreateConnection(SqlServerSettings settings, string? password, string initialCatalog)
    {
        settings.Validate(password);
        var address = settings.Server + (settings.Port != null ? "," + settings.Port :
            settings.Instance.Length > 0 ? "\\" + settings.Instance : "");
        var options = new SqlConnectionStringBuilder
        {
            DataSource = address, InitialCatalog = initialCatalog,
            IntegratedSecurity = settings.Auth == "Windows", ConnectTimeout = settings.ConnectTimeout,
            Encrypt = settings.Encryption switch
            {
                "Optional" => SqlConnectionEncryptOption.Optional,
                "Mandatory" => SqlConnectionEncryptOption.Mandatory,
                _ => throw new InvalidOperationException()
            },
            TrustServerCertificate = settings.TrustServerCertificate,
            PersistSecurityInfo = false, Pooling = false, ConnectRetryCount = 0
        };
        if (!options.IntegratedSecurity)
        {
            options.UserID = settings.Login;
            options.Password = password!;
        }
        return new SqlConnection(options.ConnectionString);
    }

    public async Task<ISqlSession> OpenAsync(SqlServerSettings settings, string? password, string initialCatalog, CancellationToken ct)
    {
        var connection = CreateConnection(settings, password, initialCatalog);
        try
        {
            await connection.OpenAsync(ct);
            return new Session(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class Session(SqlConnection connection) : ISqlSession
    {
        public async Task<DbDataReader> ReadAsync(SqlCommand command, CancellationToken ct)
        {
            command.Connection = connection;
            return await command.ExecuteReaderAsync(ct);
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
