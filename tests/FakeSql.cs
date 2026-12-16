using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using OperationsLab.Infrastructure.SqlServer;

sealed class FakeSql : ISqlConnectionFactory, ISqlSession
{
    public string Server = "fixture";
    public string Database = "LocalDatabase";
    public readonly List<string> Catalogs = [];
    public bool ShortKeys;
    public string Code = "71";
    public string? EmployeeName;
    public bool OmitName;
    public bool NoDays;
    public string Department = "";
    public string MainDepartment = "";
    public bool FixedSchema;
    public string DateType = "datetime2";
    public bool MissingAccount;
    public bool Offline;
    public bool Incomplete;
    public bool FailAttendance;
    public int Opens;
    public readonly List<(string Text, SqlParameter[] Args)> Commands = [];
    public Task<ISqlSession> OpenAsync(SqlServerSettings settings, string? password, string initialCatalog, CancellationToken ct)
    {
        Catalogs.Add(initialCatalog);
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
                if (Incomplete && name == "Field050") continue;
                var source = name[0] switch { 'B' => "Personnel", 'J' => "Attendance", _ => "Accounts" };
                if (FixedSchema && name is "Field026" or "Field050")
                    table.Rows.Add(source,name,"decimal",null,"8","0",null,"NO");
                else if (FixedSchema)
                    table.Rows.Add(source,name,name == "Field085" ? "varchar" : "char",
                        name switch { "Field085"=>"20", "Field002" or "Field052"=>"7", "Field025"=>"2", "Field092"=>"1", _=>"6" },
                        null,null,null,"NO");
                else if (ShortKeys && name is "Field002" or "Field052" or "Field085")
                    table.Rows.Add(source,name,"varchar",name == "Field085" ? "8" : "7",null,null,null,"NO");
                else
                    table.Rows.Add(source,name,name == "Field050" ? DateType : "nvarchar","16",null,null,"3","YES");
            }
        }
        else if (ShortKeys && command.CommandText.Contains("Personnel"))
        {
            Columns("Secret","Field029","Field002","Field026","Field025");
            table.Rows.Add("do-not-return","D201","0001009","20260331",Code);
        }
        else if (ShortKeys && command.CommandText.Contains("Accounts"))
        {
            Columns("Field085","PASSWORD","Field092","Field093");
            table.Rows.Add("M0001009","do-not-return","N","D201");
        }
        else if (command.CommandText.Contains("Personnel"))
        {
            Columns("Field025","Field026","Field029","Field002","Field025","Secret");
            if (FixedSchema) table.Columns["Field026"]!.DataType = typeof(decimal);
            if (!OmitName) table.Columns.Add("Field006");
            var row = table.Rows.Add(Code,"20260331",Department,"0001009","wrong","do-not-return");
            if (!OmitName && EmployeeName != null) row["Field006"] = EmployeeName;
        }
        else if (command.CommandText.Contains("Attendance"))
        {
            if (FailAttendance) throw new InvalidOperationException("do-not-return");
            Columns("Field052","Field050","PRIVATE");
            if (FixedSchema) table.Columns["Field050"]!.DataType = typeof(decimal);
            if (!NoDays) table.Rows.Add("0001009",FixedSchema ? "20260401" : "2026-03-31 12:00:00","do-not-return");
        }
        else if (command.CommandText.Contains("Accounts"))
        {
            Columns("Field093","Field092","Field085","Field092","PASSWORD");
            if (!MissingAccount) table.Rows.Add(MainDepartment,"N","M0001009","wrong","do-not-return");
        }
        else throw new Exception("unexpected SQL");
        if (ShortKeys && command.Parameters.Count > 0)
        {
            var id = (string)command.Parameters[0].Value;
            if (id != "0001009" && id != "M0001009") table.Rows.Clear();
        }
        return Task.FromResult<DbDataReader>(table.CreateDataReader());
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
