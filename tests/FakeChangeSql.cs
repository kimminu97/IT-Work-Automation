using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using OperationsLab.Changes;
using OperationsLab.Infrastructure.SqlServer;

// No SQL connection. Only exact registered command texts have a simulated result.
internal sealed class FakeChangeSql : IChangeConnection
{
    internal const string Employee = "0001009";
    internal string Number = Employee;
    internal string Name = "ignored-display";
    internal sealed record Shift(string Company, int Date, string Store, string? Detail);
    internal sealed record State(string Company, string Code, int Date, string? Department, string? Main,
        string Use, Shift[] Days);
    internal State Data = new("A", "60", 20260101, "001234", "001234", "Y",
        [new("A",20260330,"001234",null), new("A",20260331,"001234",""),
         new("A",20260401,"001234","a"), new("A",20260402,"001234","b")]);
    internal ServerIdentity Identity = new("fixture","v1","LocalDatabase");
    internal int Hr = 1, Users = 1, Opens, Begins, Commits, Rollbacks, PostReads;
    internal string Fault = "";
    internal CancellationTokenSource? Cancel;
    internal readonly List<string> Writes = [];
    private State? prior;
    private bool committed;

    internal Task<IChangeConnection> Open(Scope scope, Plan plan, CancellationToken ct)
    {
        Opens++;
        committed = false;
        return Task.FromResult<IChangeConnection>(this);
    }
    public Task Begin(CancellationToken ct)
    {
        if (prior != null) throw new InvalidOperationException();
        Begins++;
        prior = Data;
        return Task.CompletedTask;
    }
    public Task Commit()
    {
        Commits++;
        prior = null;
        committed = true;
        if (Fault == "commit") throw new IOException();
        return Task.CompletedTask;
    }
    public Task Rollback()
    {
        Rollbacks++;
        if (Fault == "rollback") throw new IOException();
        Data = prior!;
        prior = null;
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync()
    {
        prior=null;
        return ValueTask.CompletedTask;
    }

    private static DataTable Table(params (string Name, Type Type)[] columns)
    {
        var table = new DataTable();
        foreach (var c in columns) table.Columns.Add(c.Name,c.Type);
        return table;
    }

    private DataTable Schema()
    {
        var t = Table(("Table",typeof(string)),("Column",typeof(string)),("Type",typeof(string)),
            ("Length",typeof(int)),("Precision",typeof(int)),("Scale",typeof(int)),
            ("Nullable",typeof(bool)),("Key",typeof(int)),("Computed",typeof(bool)),("Masked",typeof(bool)));
        void Add(string table, string name, string type, int len, int key = 0) =>
            t.Rows.Add(table,name,type,len,type == "decimal" ? 8 : 0,0,false,key,false,false);
        Add("Personnel","Field001","char",1,Fault=="key" ? 0 : 1);
        Add("Personnel","Field002","char",7,2);
        Add("Personnel","Field025","char",2);
        Add("Personnel","Field026",Fault=="type" ? "float" : "decimal",5);
        Add("Personnel","Field029","char",6);
        Add("Attendance","Field049","char",1,1);
        Add("Attendance","Field050","decimal",5,2);
        Add("Attendance","Field051","char",6,3);
        Add("Attendance","Field052","char",7,4);
        Add("Attendance","Detail","varchar",20);
        Add("Accounts","Field085","varchar",20,1);
        Add("Accounts","Field093","char",6);
        Add("Accounts","Field092","char",1);
        return t;
    }

    public Task<DbDataReader> ReadAsync(SqlCommand cmd, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (cmd.CommandTimeout != 17) throw new InvalidDataException();
        var text = cmd.CommandText;
        bool FileIs(string name, string suffix = "") =>
            text == File.ReadAllText(Path.Combine(AppContext.BaseDirectory, name)) + suffix;
        bool Step(string file, string suffix = "") => FileIs("Retirement/Sql/" + file + ".sql",suffix);
        int Date() => checked((int)(decimal)cmd.Parameters["@RetireDate"].Value);
        DataTable t;
        if (FileIs("Infrastructure/SqlServer/Identity.sql"))
        {
            t = Table(("Server",typeof(string)),("Version",typeof(string)),("DB",typeof(string)));
            t.Rows.Add(Identity.Server,Identity.Version,Identity.Database);
        }
        else if (FileIs("WriteSchema.sql")) t = Schema();
        else if (Step("SelectEmployee"))
        {
            if (committed)
            {
                PostReads++;
                if (Fault == "final") throw new IOException();
            }
            t = Table(("Field001",typeof(string)),("Field002",typeof(string)),("Field025",typeof(string)),
                ("Field026",typeof(decimal)),("Field029",typeof(string)),("Field006",typeof(string)));
            for (int i=0;i<Hr;i++)
                t.Rows.Add(i==0 ? Data.Company : "B",Number,Data.Code,Data.Date,Data.Department,Name);
        }
        else if (Step("SelectAttendance"))
        {
            t = Table(("Field049",typeof(string)),("Field050",typeof(decimal)),("Field051",typeof(string)),
                ("Field052",typeof(string)),("Detail",typeof(string)));
            foreach (var day in Data.Days.Where(d=>d.Date>Date()))
                t.Rows.Add(day.Company,day.Date,day.Store,Number,day.Detail);
        }
        else if (Step("SelectAccount"))
        {
            t = Table(("Field085",typeof(string)),("Field093",typeof(string)),("Field092",typeof(string)),
                ("PASSWORD",typeof(string)));
            for (int i=0;i<Users;i++) t.Rows.Add("M"+Number,Data.Main,Data.Use,"ignored-sensitive");
        }
        else
        {
            if (prior == null) throw new InvalidOperationException();
            string file = new[]{"UpdateEmployee","DeleteAttendance","UpdateAccount"}.Single(f=>Step(f,Plan.Meter));
            Writes.Add(file);
            if (Fault == file || Fault is "deadlock" or "rollback") throw new InvalidOperationException("private-fixture");
            if (Fault == "timeout") throw new TimeoutException();
            long count = 1;
            switch (file)
            {
                case "UpdateEmployee":
                    Data = Data with { Code="71", Date=Date(), Department=Fault=="null" ? null : "      ",
                        Company=Fault=="wrongKey" ? "B" : Data.Company };
                    break;
                case "DeleteAttendance":
                    count = Data.Days.Count(d=>d.Date>Date());
                    if (Fault != "residual") Data = Data with { Days=Data.Days.Where(d=>d.Date<=Date()).ToArray() };
                    if (Fault == "count") count++;
                    Cancel?.Cancel();
                    break;
                case "UpdateAccount":
                    Data = Data with { Use=Fault=="goal" ? "Y" : "N", Main=Fault=="nullMain" ? null : "" };
                    break;
            }
            // DataTableReader.RecordsAffected is not the DML count. Only the metering row is authoritative.
            t = Table(("LabAffected",typeof(long)),("LabState",typeof(short)),("LabDepth",typeof(int)));
            if (Fault != "missingMeter") t.Rows.Add(count,1,Fault=="depth" ? 2 : 1);
            if (Fault == "extra") return Task.FromResult<DbDataReader>(new DataTableReader([t,t.Copy()]));
        }
        return Task.FromResult<DbDataReader>(t.CreateDataReader());
    }
}
