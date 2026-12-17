using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Retirement;

namespace OperationsLab.Changes;

internal interface IChangeConnection : ISqlSession
{
    Task Begin(CancellationToken ct);
    Task Commit();
    Task Rollback();
}

// Only the isolated engine assembly references this adapter. No web registration or startup option.
internal sealed class ChangeConnection : IChangeConnection
{
    private readonly SqlConnection connection;
    private SqlTransaction? transaction;
    private readonly Plan plan;
    private int nextWrite;
    private bool completed;
    private ChangeConnection(SqlConnection connection, Plan plan) => (this.connection, this.plan) = (connection, plan);

    internal static async Task<IChangeConnection> Open(SqlServerSettings settings, string? password, Plan plan, CancellationToken ct)
    {
        if (settings!=LabTarget.Settings || password!=null || System.Transactions.Transaction.Current != null)
            throw new InvalidOperationException();
        LabTarget.CheckLocal();
        var connection = ConnectionFactory.CreateConnection(settings, password, SqlCatalog.Database);
        try
        {
            await connection.OpenAsync(ct);
            await LabTarget.Verify(connection,ct);
            return new ChangeConnection(connection, plan);
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    public async Task Begin(CancellationToken ct)
    {
        transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
    }

    public async Task<DbDataReader> ReadAsync(SqlCommand command, CancellationToken ct)
    {
        var active = completed ? null : transaction;
        if (command.CommandType != CommandType.Text || !plan.Permits(command.CommandText, active == null ? null : nextWrite))
            throw new InvalidOperationException();
        if (command.CommandText.EndsWith(Plan.Meter, StringComparison.Ordinal)) nextWrite++;
        command.Connection = connection;
        command.Transaction = active;
        return await command.ExecuteReaderAsync(ct);
    }

    public async Task Commit()
    {
        if (nextWrite != 3) throw new InvalidOperationException();
        await transaction!.CommitAsync(CancellationToken.None);
        completed = true;
    }

    public Task Rollback() => transaction!.RollbackAsync(CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        try { if (transaction != null) await transaction.DisposeAsync(); }
        finally { await connection.DisposeAsync(); }
    }
}
