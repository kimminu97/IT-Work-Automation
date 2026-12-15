using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using OperationsLab.Infrastructure.SqlServer;

sealed class FakeSql : ISqlConnectionFactory, ISqlSession
{
    public string Server = "fixture";
    public string Database = "default";
    public string Code = "71";
    public string DateType = "datetime2";
    public bool MissingAccount;
    public bool Offline;
    public bool FailAttendance;
    public int Opens;
    public readonly List<(string Text, SqlParameter[] Args)> Commands = [];
    public Task<ISqlSession> OpenAsync(SqlServerSettings settings, string? password, CancellationToken ct)
    {
        Opens++;
        if (Offline) throw new InvalidOperationException("simulated");
        return Task.FromResult<ISqlSession>(this);
    }

    public Task<DbDataReader> ReadAsync(SqlCommand command, CancellationToken ct)
    {
        Commands.Add((command.CommandText,command.Parameters.Cast<SqlParameter>().ToArray()));
        if (!command.CommandText.StartsWith("SELECT ",StringComparison.Ordinal)) throw new Exception("unexpected SQL");
        var table = new DataTable();
        void Columns(params string[] names)
        {
            foreach (var name in names) table.Columns.Add(name,typeof(string));
        }
        if (command.CommandText.Contains("SERVERPROPERTY"))
        {
            Columns("ServerName","ProductVersion","DatabaseName");
            table.Rows.Add(Server,"test",Database);
        }
        else if (command.CommandText.Contains("INFORMATION_SCHEMA"))
        {
            Columns("Table","Column","Type","Length","Precision","Scale","TimePrecision","Nullable");
            foreach (var name in new[]{"Field002","Field025","Field026","Field029","Field052","Field050","Field085","Field093","Field092"})
            {
                var source = name[0] switch { 'B' => "Personnel", 'J' => "Attendance", _ => "Accounts" };
                table.Rows.Add(source,name,name == "Field050" ? DateType : "nvarchar","16",null,null,"3","YES");
            }
        }
        else if (command.CommandText.Contains("Personnel"))
        {
            Columns("Field025","Field026","Field029","Field002","Field025","Secret");
            table.Rows.Add(Code,"20260331","","0001009","wrong","do-not-return");
        }
        else if (command.CommandText.Contains("Attendance"))
        {
            if (FailAttendance) throw new InvalidOperationException("do-not-return");
            Columns("Field052","Field050","PRIVATE");
            table.Rows.Add("0001009","2026-03-31 12:00:00","do-not-return");
        }
        else if (command.CommandText.Contains("Accounts"))
        {
            Columns("Field093","Field092","Field085","Field092","PASSWORD");
            if (!MissingAccount) table.Rows.Add("","N","M0001009","wrong","do-not-return");
        }
        else throw new Exception("unexpected SQL");
        return Task.FromResult<DbDataReader>(table.CreateDataReader());
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
