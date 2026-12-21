using System.Data;
using Microsoft.Data.SqlClient.Server;
using System.Text.Json;
using OperationsLab.Changes;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Retirement;

internal sealed class ChangeTests
{
    private static readonly Target Input = new(FakeChangeSql.Employee, "2026-03-31");
    private readonly FakeChangeSql db = new();
    private readonly TestClock clock = new();
    private readonly Guid revision = Guid.NewGuid();
    private Scope? scope;
    private readonly ChangeEngine engine;
    private readonly SemaphoreSlim localGate=new(1,1);
    private ChangeTests(string? root = null)
    {
        scope = new(Guid.NewGuid(), Guid.NewGuid(), revision, db.Identity, 17);
        engine = new(root ?? AppContext.BaseDirectory, clock, localGate, () => scope, db.Open);
    }

    private static void Check(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? expr = null)
    {
        if (!ok) throw new InvalidDataException(expr);
    }

    private Task<Preview> Inspect() => engine.Inspect(Input, revision);
    private async Task<Guid> Permit(bool warning = false)
    {
        var p = await Inspect();
        Check(p.State == (warning ? Outcome.WarningRequired : Outcome.Ready));
        var a = await engine.Approve(p.Token!.Value, Input, revision, true, warning);
        Check(a.State == Outcome.Approved && db.Begins == 0);
        return a.Token!.Value;
    }
    private Task<Result> RunToken(Guid token) => engine.Execute(token, Input, revision);
    private async Task Block(Reason reason)
    {
        var begins = db.Begins;
        var p = await Inspect();
        Check(p.State == Outcome.Blocked && p.Token == null && p.Policy!.Warning == null &&
            p.Policy.Blocks.Any(b => b.Code == reason) && db.Begins == begins);
    }

    private static async Task LockBudget()
    {
        // Hold the first execution at its session gate, queue a second, then let the
        // second wait on its engine gate. No individual wait is allowed a fresh 30s.
        var owner=new ChangeTests();
        var next=new ChangeTests();
        using var session=new SemaphoreSlim(0,1);
        var first=owner.engine.Execute(await owner.Permit(),Input,owner.revision,default,session);
        var permit=await next.Permit();
        await next.localGate.WaitAsync();
        using var other=new SemaphoreSlim(1,1);
        var second=next.engine.Execute(permit,Input,next.revision,default,other);
        await Task.Delay(3000);
        session.Release();
        Check((await first).State==Outcome.Committed);
        var timeout=await second;
        Check(timeout.Error==Reason.WaitTimeout && timeout.QueueMs is >=29900 and <32500 &&
            next.db.Opens==2 && next.db.Begins==0 && next.localGate.CurrentCount==0 && other.CurrentCount==1);
        next.localGate.Release();
        Check((await next.RunToken(permit)).State==Outcome.Blocked);
        Console.WriteLine($"PASS one 30s common/session/engine budget {timeout.QueueMs:F1}ms; zero DML");
        foreach(bool engine in new[]{false,true})
        {
            var fixture=new ChangeTests();
            var p=await fixture.Inspect();
            var token=await fixture.engine.Approve(p.Token!.Value,Input,fixture.revision,true,false);
            using var locked=new SemaphoreSlim(engine?1:0,1);
            if(engine) await fixture.localGate.WaitAsync();
            var task=fixture.engine.Execute(token.Token!.Value,Input,fixture.revision,default,locked);
            Check(fixture.engine.CancelWait(token.ExecutionId!.Value));
            Check((await task).Error==Reason.WaitCancelled && fixture.db.Begins==0 && locked.CurrentCount==(engine?1:0));
            if(engine) fixture.localGate.Release();
            Check((await fixture.RunToken(await fixture.Permit())).State==Outcome.Committed);
        }
        Console.WriteLine("PASS cancel after common grant on both subsequent gates, next request committed");
    }

    private static async Task QueueChecks()
    {
        foreach(var mode in new[]{"cancel","expire","disconnect","revision","inspect","name","run"})
        {
            var first=new ChangeTests();
            var next=new ChangeTests();
            using var held=new SemaphoreSlim(0,1);
            var one=first.engine.Execute(await first.Permit(),Input,first.revision,default,held);
            var p=await next.Inspect();
            var a=await next.engine.Approve(p.Token!.Value,Input,next.revision,true,false);
            var id=a.ExecutionId!.Value;
            var two=next.RunToken(a.Token!.Value);
            Check(next.engine.Progress(id)=="Waiting" && next.db.Begins==0);
            Check(!first.engine.CancelWait(id));
            Check((await next.RunToken(a.Token.Value)).State==Outcome.Blocked);
            switch(mode)
            {
                case "cancel": Check(next.engine.CancelWait(id) && (await two).Error==Reason.WaitCancelled); break;
                case "expire": next.clock.Now=next.clock.Now.AddMinutes(16); break;
                case "disconnect": next.scope=null; break;
                case "revision": next.scope=next.scope! with {Revision=Guid.NewGuid()}; break;
                case "inspect": await next.Inspect(); break;
                case "name": next.db.Name="changed"; break;
            }
            held.Release();
            Check((await one).State==Outcome.Committed);
            var r=await two;
            Check((mode=="run"?r.State==Outcome.Committed:r.Attempted.Length==0) && !next.engine.CancelWait(id));
            if(mode!="run" && mode!="name") Check(next.db.Begins==0);
        }
        Console.WriteLine("PASS process queue, duplicate, cancellation, expiry, disconnect, revision and stale data");
    }

    private static async Task Policies()
    {
        var f = new ChangeTests();
        var d = f.db;
        var initial = d.Data;
        Check((await f.Inspect()).Expected == new Counts(1,2,1));
        d.Data = initial with { Code="99", Days=[] };
        Check((await f.Inspect()).State == Outcome.Ready);
        d.Data = initial with { Code="71", Date=20260331 };
        var p = await f.Inspect();
        Check(p.Policy!.Warning?.Code == Reason.RemainingDays);
        var missing = await f.engine.Approve(p.Token!.Value, Input, f.revision, true, false);
        Check(missing.State == Outcome.WarningRequired && missing.Token == null);
        Check((await f.RunToken(p.Token.Value)).State == Outcome.Blocked);
        var allowed = await f.RunToken(await f.Permit(true));
        Check(allowed.State == Outcome.Committed && allowed.WarningConfirmed && d.Writes.Count == 3);
        await f.Block(Reason.Completed);
        d.Data = d.Data with { Main="      ", Department="" };
        await f.Block(Reason.Completed);
        d.Data = d.Data with { Main="\t" };
        Check((await f.Inspect()).State == Outcome.Ready);
        d.Data = initial with { Code="71" };
        await f.Block(Reason.DateMismatch);
        d.Data = d.Data with { Days=[] };
        await f.Block(Reason.DateMismatch);
        Check((await f.Inspect()).Policy is { RegisteredDate:"20260101", RequestedDate:"20260331" });
        d.Data = initial;
        d.Hr = 0;
        await f.Block(Reason.MissingPerson);
        d.Hr = 2;
        await f.Block(Reason.MultiplePeople);
        d.Hr = 1;
        d.Users = 0;
        await f.Block(Reason.MissingAccount);
        d.Users = 2;
        await f.Block(Reason.MultipleAccounts);
        d.Users = 1;
        foreach (var shift in new[]{initial.Days[2] with { Store="001235" }, initial.Days[2] with { Company="B" }})
        {
            d.Data = initial with { Days=[..initial.Days,shift] };
            await f.Block(Reason.DuplicateDay);
            d.Data = d.Data with { Code="71", Date=20260331 };
            await f.Block(Reason.DuplicateDay);
            var detail = (await f.Inspect()).Policy!.Duplicates.Single();
            Check(detail.Date == "20260401" && detail.Count == 2 && detail.Keys.Distinct().Count() == 2);
        }
        d.Users = 0;
        Check((await f.Inspect()).Policy!.Blocks.Length == 2);
    }

    private static void Binding()
    {
        ColumnInfo[] cols = [new("Personnel","Field002","char",7,null,null,null,false),
            new("Attendance","Field052","char",7,null,null,null,false),
            new("Accounts","Field085","varchar",20,null,null,null,false),
            new("Personnel","Field026","decimal",5,8,0,null,false),
            new("Attendance","Field050","decimal",5,8,0,null,false)];
        foreach (var number in new[]{Input.EmpNo,new string('0',45)})
        {
            var plan = new Plan(AppContext.BaseDirectory, Input with { EmpNo=number });
            foreach (bool write in new[]{true,false})
            for (int i=0;i<3;i++)
            {
                using var cmd = plan.Command(i,write,cols,17);
                var id = cmd.Parameters[i==2 ? "@UserId" : "@EmpNo"];
                Check((string)id.Value == (i==2 ? "M"+number : number) && id.Size >= ((string)id.Value).Length &&
                    id.Size >= (i==2 ? 33 : 32) && id.SqlDbType == SqlDbType.VarChar);
                if (cmd.Parameters.Contains("@RetireDate"))
                    Check(cmd.Parameters["@RetireDate"] is { SqlDbType:SqlDbType.Decimal, Precision:8, Scale:0, Value:20260331m });
                Check(plan.Permits(cmd.CommandText,i) && !plan.Permits(cmd.CommandText+" ",i));
                if (write) Check(!plan.Permits(cmd.CommandText,null) && !plan.Permits(cmd.CommandText,i+1));
            }
        }
        cols[3] = cols[3] with { Type="date" };
        var test = new Plan(AppContext.BaseDirectory, Input);
        using var hr = test.Command(0,true,cols,17);
        using var day = test.Command(1,true,cols,17);
        Check(hr.Parameters["@RetireDate"].SqlDbType == SqlDbType.Date &&
            day.Parameters["@RetireDate"].SqlDbType == SqlDbType.Decimal);
    }

    private static async Task Drift()
    {
        var approval = new ChangeTests();
        var preview = await approval.engine.Inspect(Input, approval.scope!.Revision);
        Check(preview.ExecutionSql?.Meter == Plan.Meter);
        Check(preview.ExecutionSql!.Commands[0].Parameters.Any(p => p.Contains("Decimal(8,0)")));
        approval.db.Name = "changed before approval";
        var denied = await approval.engine.Approve(preview.Token!.Value, Input, approval.scope!.Revision, true, false);
        Check(denied.State == Outcome.Refresh && denied.Error == Reason.Stale && approval.db.Writes.Count == 0);

        var execution = new ChangeTests();
        var permit = await execution.Permit();
        execution.db.Name = "changed before execution";
        var deniedExecution = await execution.RunToken(permit);
        Check(deniedExecution.Error == Reason.Stale && deniedExecution.Attempted.Length == 0 &&
            execution.db.Writes.Count == 0 && execution.db.Commits == 0);
        Check(!System.Text.Json.JsonSerializer.Serialize(deniedExecution).Contains(execution.db.Name));

        foreach (var change in new[]{"company","store","detail","new","duplicate","hr","account","null"})
        {
            var f = new ChangeTests();
            var token = await f.Permit();
            var s = f.db.Data;
            var day = s.Days[2];
            f.db.Data = change switch
            {
                "company" => s with { Company="B" },
                "store" => s with { Days=[day with { Store="001235" },s.Days[3]] },
                "detail" => s with { Days=[day with { Detail="a " },s.Days[3]] },
                "new" => s with { Days=[..s.Days,day with { Date=20260403 }] },
                "duplicate" => s with { Days=[..s.Days,day with { Company="B" }] },
                "hr" => s with { Department="001236" },
                "account" => s with { Use="N" },
                _ => s with { Days=[day with { Detail=null },s.Days[3]] }
            };
            var r = await f.RunToken(token);
            Check(r.State == Outcome.RolledBack && r.Error == Reason.Stale && f.db.Writes.Count == 0);
            if (change == "duplicate") Check(r.Policy!.Duplicates.Length == 1);
        }
        string Hash(object a, object b)
        {
            using var table = new DataTable();
            table.Columns.Add("a",typeof(object));
            table.Columns.Add("b",typeof(object));
            table.Rows.Add(a,b);
            using var reader = table.CreateDataReader();
            reader.Read();
            return Rows.Hash(reader);
        }
        Check(Hash("ab","c") != Hash("a","bc") && Hash(DBNull.Value,"") != Hash("","") &&
            Hash(1,"") != Hash("1","") && Hash(DateTime.UnixEpoch,"") != Hash(DateTime.UnixEpoch.AddTicks(1),""));
    }

    private static async Task ApprovalChecks()
    {
        var sandbox = new ChangeTests();
        var tempStore=Directory.CreateTempSubdirectory();
        try
        {
            var isolated = ChangeEngine.ForSqlServer(AppContext.BaseDirectory, sandbox.clock, new(1),
                () => sandbox.scope, _ => new SaveSettings { Settings = new("Mock", CommandTimeout:17) },
                new History(Path.Combine(tempStore.FullName,"history.db"),"test",ExecutionKind.SqlServer));
            Check((await isolated.Inspect(Input,sandbox.revision)).State == Outcome.Refresh);
        }
        finally { tempStore.Delete(true); }
        var pendingChange=await sandbox.Inspect();
        sandbox.db.Data=sandbox.db.Data with { Days=[..sandbox.db.Data.Days,new("X",20260403,"001223",null)] };
        Check(pendingChange.View!.Data.Days.Length==2 && pendingChange.Expected!.Days==2);
        Check((await sandbox.engine.Approve(pendingChange.Token!.Value,Input,sandbox.revision,true,false)).State==Outcome.Refresh);
        var sameKey=await sandbox.Inspect();
        sandbox.db.Data.Days[2]=sandbox.db.Data.Days[2] with { Detail="different" };
        Check((await sandbox.engine.Approve(sameKey.Token!.Value,Input,sandbox.revision,true,false)).State==Outcome.Refresh);
        var cancel=await sandbox.Permit();
        await sandbox.engine.Cancel(cancel);
        Check((await sandbox.RunToken(cancel)).State==Outcome.Blocked && sandbox.db.Begins==0);
        foreach (var change in new[]{"expired","revision","empty","server","db","session","actor","disconnect","key","type","date","employee"})
        {
            var f = new ChangeTests();
            var token = await f.Permit();
            var rev = f.revision;
            var input = Input;
            switch (change)
            {
                case "expired": f.clock.Now = f.clock.Now.AddMinutes(15); break;
                case "revision": f.scope = f.scope! with { Revision=Guid.NewGuid() }; break;
                case "empty": rev = Guid.Empty; break;
                case "server": f.db.Identity = f.db.Identity with { Server="other" }; break;
                case "db": f.db.Identity = f.db.Identity with { Database="other" }; break;
                case "session": f.scope = f.scope! with { Session=Guid.NewGuid() }; break;
                case "actor": f.scope = f.scope! with { Actor=Guid.NewGuid() }; break;
                case "disconnect": f.scope = null; break;
                case "date": input = input with { RetireDate="2026-04-01" }; break;
                case "employee": input = input with { EmpNo="0001010" }; break;
                default: f.db.Fault = change; break;
            }
            var result = await f.engine.Execute(token,input,rev);
            Check(result.State == Outcome.Refresh && f.db.Begins == 0);
            Check((await f.RunToken(token)).State == Outcome.Blocked);
        }
        var g = new ChangeTests();
        var inspect = await g.Inspect();
        Check((await g.engine.Approve(inspect.Token!.Value,Input,g.revision,false,true)).State == Outcome.Blocked);
        var pending = await g.Inspect();
        Check((await g.RunToken(pending.Token!.Value)).State == Outcome.Blocked);
        var key = await g.Permit();
        var both = await Task.WhenAll(Task.Run(()=>g.RunToken(key)),Task.Run(()=>g.RunToken(key)));
        Check(both.Count(r=>r.State==Outcome.Committed)==1 && both.Count(r=>r.State==Outcome.Blocked)==1 &&
            g.db.Begins==1 && g.db.Commits==1);

        var temp = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var folder in new[]{"Retirement/Sql","Infrastructure/SqlServer",""})
            {
                var dest = Directory.CreateDirectory(Path.Combine(temp.FullName,folder));
                foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory,folder),"*.sql"))
                    File.Copy(file, Path.Combine(dest.FullName,Path.GetFileName(file)));
            }
            foreach (var file in new[]{"Retirement/Sql/UpdateAccount.sql","Retirement/Sql/SelectEmployee.sql","WriteSchema.sql","Infrastructure/SqlServer/Identity.sql"})
            {
                var f = new ChangeTests(temp.FullName);
                var token = await f.Permit();
                var path = Path.Combine(temp.FullName,file);
                File.AppendAllText(path," ");
                Check((await f.RunToken(token)).Error == Reason.SqlChanged && f.db.Opens==2 && f.db.Writes.Count==0);
                File.Copy(Path.Combine(AppContext.BaseDirectory,file),path,true);
            }
        }
        finally { temp.Delete(true); }
    }

    private static async Task Transactions()
    {
        foreach (bool empty in new[]{true,false})
        {
            var f = new ChangeTests();
            var d = f.db;
            if (empty) d.Data = d.Data with { Days=d.Data.Days[..2] };
            var token = await f.Permit();
            d.Data = d.Data with { Days=d.Data.Days.Reverse().ToArray() };
            var r = await f.RunToken(token);
            Check(r.State == Outcome.Committed && r.Commit == Resolution.Confirmed && r.Final != null &&
                r.Expected == new Counts(1,empty ? 0 : 2,1) && r.Verified == r.Expected && d.PostReads == 1);
            Check(r.Measured.Select(m=>m.Affected).SequenceEqual(new long[]{1,empty ? 0 : 2,1}));
            Check(d.Writes.SequenceEqual(new[]{"UpdateEmployee","DeleteAttendance","UpdateAccount"}));
            Check(d.Data.Days.Select(s=>s.Date).Order().SequenceEqual(new[]{20260330,20260331}));
            var json = JsonSerializer.Serialize(r);
            Check(!json.Contains("ignored-display") && !json.Contains("ignored-sensitive") && !json.Contains("Fingerprint"));
        }
        foreach (var fault in new[]{"UpdateEmployee","DeleteAttendance","UpdateAccount","count","wrongKey","null","nullMain",
            "goal","residual","missingMeter","depth","extra","deadlock","timeout","cancel","commit","rollback","final"})
        {
            var f = new ChangeTests();
            var token = await f.Permit();
            var d = f.db;
            var before = d.Data;
            d.Fault = fault;
            using var cancel = new CancellationTokenSource();
            if (fault=="cancel") d.Cancel = cancel;
            var r = await f.engine.Execute(token,Input,f.revision,cancel.Token);
            Check(d.Begins==1 && d.Opens==3 && d.Writes.Distinct().Count()==d.Writes.Count);
            Check(!JsonSerializer.Serialize(r).Contains("private-fixture"));
            switch (fault)
            {
                case "commit":
                    Check(r.State==Outcome.CommitUnknown && r.Commit==Resolution.Unknown && d.Rollbacks==0);
                    break;
                case "final":
                    Check(r.State==Outcome.CommittedReadFailed && r.Commit==Resolution.Confirmed && d.Rollbacks==0);
                    break;
                case "rollback":
                    Check(r.State==Outcome.RollbackUnknown && r.Rollback==Resolution.Unknown && d.Rollbacks==1);
                    break;
                default:
                    Check(r.State==Outcome.RolledBack && r.Rollback==Resolution.Confirmed && d.Rollbacks==1 &&
                        d.Commits==0 && d.Data==before && r.Verified==null);
                    if (fault=="count") Check(r.Expected!.Days==2 && r.Measured[1].Affected==3);
                    if (fault=="timeout") Check(r.Error==Reason.Timeout);
                    if (fault=="cancel") Check(r.Error==Reason.Cancelled && d.Writes.Count==2);
                    if (fault=="missingMeter" || fault=="extra") Check(r.Measured.Length==0);
                    break;
            }
            if (r.State!=Outcome.RolledBack) Check(r.Guidance!=null);
            Check((await f.RunToken(token)).State == Outcome.Blocked);
        }
    }

    private static List<Action> MetadataChecks(LabTarget.Facts ok)
    {
        (string Name,SqlDbType Type,object? Value)[] server=[
            ("MachineName",SqlDbType.NVarChar,ok.MachineName),
            ("ServerName",SqlDbType.NVarChar,ok.ServerName),
            ("InstanceName",SqlDbType.NVarChar,ok.InstanceName),
            ("Edition",SqlDbType.NVarChar,ok.Edition),
            ("ProductVersion",SqlDbType.NVarChar,ok.Version),
            ("Transport",SqlDbType.NVarChar,ok.Transport),
            ("Authentication",SqlDbType.NVarChar,ok.Authentication),
            ("DatabaseName",SqlDbType.NVarChar,ok.Database),
            ("DatabaseId",SqlDbType.Int,ok.Id),
            ("LoginName",SqlDbType.NVarChar,ok.Login),
            ("UserName",SqlDbType.NVarChar,ok.User),
            ("IsSysAdmin",SqlDbType.Int,ok.Admin),
            ("IsDbOwner",SqlDbType.Int,ok.Owner),
            ("HasControl",SqlDbType.Int,ok.Control)];
        (string Name,SqlDbType Type,object? Value)[] marker=[
            ("Marker",SqlDbType.UniqueIdentifier,Guid.Parse(LabTarget.Marker)),
            ("HostName",SqlDbType.NVarChar,LabTarget.Server),
            ("DatabaseId",SqlDbType.Int,5),("FixtureVersion",SqlDbType.Int,1),("IsReady",SqlDbType.Bit,true)];

        static SqlDataRecord Record((string Name,SqlDbType Type,object? Value)[] fields)
        {
            var row=new SqlDataRecord(fields.Select(f=>f.Type is SqlDbType.NVarChar or SqlDbType.VarChar
                ? new SqlMetaData(f.Name,f.Type,128) : new SqlMetaData(f.Name,f.Type)).ToArray());
            for(int i=0;i<fields.Length;i++) row.SetValue(i,fields[i].Value!);
            return row;
        }
        var check=new TargetCheck();
        Check(check.Server(Record(server))==ok);
        check.Marker(Record(marker));
        check.Stage("local","LabTarget.CheckLocal");
        var early=check.Diagnostic(new InvalidCastException("SECRET"));
        Check(!early.Contains("SECRET") && early.Contains("column=-") && early.Contains("stage=local"));

        List<Action> invalid=[];
        void Reject(SqlDataRecord row,int index,bool identity=false,string? expected=null)
        {
            string label=(identity?marker:server)[index].Name;
            void Read()
            {
                if(identity) check.Marker(row);
                else LabTarget.RequireServer(check.Server(row));
            }
            try { Read(); throw new Exception("Accepted invalid metadata"); }
            catch(InvalidDataException ex)
            {
                var detail=check.Diagnostic(ex);
                Check(detail.Contains($"column={label}[{index}]") && !detail.Contains("SECRET") &&
                    !detail.Contains(ok.Login) && (expected==null || detail.Contains(expected)));
                if(expected=="int/smallint") Console.WriteLine("Synthetic diagnostic: "+detail);
            }
            invalid.Add(Read);
        }
        Reject(Record([..server[..8],("DatabaseId",SqlDbType.SmallInt,(short)5),..server[9..]]),8,expected:"int/smallint");
        Reject(Record([..server[..8],("DatabaseId",SqlDbType.BigInt,1L+int.MaxValue),..server[9..]]),8);
        Reject(Record([("MachineName",SqlDbType.VarChar,"SECRET"),..server[1..]]),0);
        Reject(Record([server[1],server[0],..server[2..]]),0);
        Reject(Record([("MachineName",SqlDbType.NVarChar,null),..server[1..]]),0,expected:"DBNull=True");
        for(int i=11;i<=13;i++)
        {
            var copy=server.ToArray();
            copy[i].Value=DBNull.Value;
            Reject(Record(copy),i,expected:"DBNull=True");
        }
        Reject(Record(server[..13]),13);
        Reject(Record([("Marker",SqlDbType.NVarChar,LabTarget.Marker),..marker[1..]]),0,true);
        Reject(Record([..marker[..4],("IsReady",SqlDbType.Int,1)]),4,true);
        Reject(Record([..marker[..4],("IsReady",SqlDbType.Bit,DBNull.Value)]),4,true,"DBNull=True");
        return invalid;
    }

    private static async Task TargetChecks()
    {
        var ok = new LabTarget.Facts(LabTarget.Machine,LabTarget.Server,"LocalTest",
            "Developer Edition (64-bit)","ExampleVersion","Shared memory","NTLM","LocalDatabase",5,
            LabTarget.Runner,"FixtureUser",0,0,0);
        LabTarget.RequireServer(ok);
        var marker=Guid.Parse(LabTarget.Marker);
        LabTarget.RequireMarker(marker,LabTarget.Server,5,1,true);
        using var offline=ConnectionFactory.CreateConnection(LabTarget.Settings,null,"LocalDatabase");
        var options=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(offline.ConnectionString);
        LabTarget.RequireOptions(options);
        var invalid=new LabTarget.Facts[] {
            ok with { MachineName="other" },ok with { ServerName="other" },ok with { InstanceName="other" },
            ok with { InstanceName="" },ok with { Database="other" },ok with { Id=6 },
            ok with { Authentication="SQL" },ok with { Transport="TCP" },ok with { Transport="Named pipe" },
            ok with { Login="another" },ok with { User="dbo" },ok with { Admin=1 },ok with { Owner=1 },
            ok with { Control=1 },ok with { Version="15.0" },ok with { Edition="Express" }
        };
        List<Action> checks=invalid.Select<LabTarget.Facts,Action>(f=>()=>LabTarget.RequireServer(f)).ToList();
        checks.AddRange([
            ()=>LabTarget.RequireMarker(null,LabTarget.Server,5,1,true),
            ()=>LabTarget.RequireMarker(Guid.Empty,LabTarget.Server,5,1,true),
            ()=>LabTarget.RequireMarker(marker,"other",5,1,true),
            ()=>LabTarget.RequireMarker(marker,LabTarget.Server,6,1,true),
            ()=>LabTarget.RequireMarker(marker,LabTarget.Server,5,2,true),
            ()=>LabTarget.RequireMarker(marker,LabTarget.Server,5,1,false),
            ()=>LabTarget.RequireOptions(new(options.ConnectionString){IntegratedSecurity=false}),
            ()=>LabTarget.RequireOptions(new(options.ConnectionString){DataSource="tcp:invalid"}),
            ()=>LabTarget.RequireOptions(new(options.ConnectionString){DataSource="np:invalid"}),
            ()=>LabTarget.RequireOptions(new(options.ConnectionString){ConnectRetryCount=1})
        ]);
        Check(checks.Count==26);
        checks.Add(()=>LabTarget.RequireServer(ok with { Version="OtherVersion" }));
        var metadata=MetadataChecks(ok);
        foreach(var reject in checks.Concat(metadata))
        {
            var fake=new FakeChangeSql();
            var scope=new Scope(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),fake.Identity,17);
            int attempts=0;
            var engine=new ChangeEngine(AppContext.BaseDirectory,new TestClock(),new(1),()=>scope,
                (s,p,ct)=>{
                    if(++attempts>=3) reject();
                    return fake.Open(s,p,ct);
                });
            var preview=await engine.Inspect(Input,scope.Revision);
            var permit=await engine.Approve(preview.Token!.Value,Input,scope.Revision,true,false);
            var result=await engine.Execute(permit.Token!.Value,Input,scope.Revision);
            Check(result.State==Outcome.Refresh && result.Error==Reason.Identity && attempts==3 &&
                result.Attempted.Length==0 && fake.Writes.Count==0 && fake.Begins==0);
        }
        Console.WriteLine($"PASS {checks.Count} invalid targets, no retry or DML");
        Console.WriteLine($"PASS valid server and marker, redaction, {metadata.Count} invalid metadata cases, no transaction or DML");
        var pending=new HashSet<string>();
        var done=new HashSet<string>{"9901001","9901002","9901003","9901012","9901013","0001009"};
        for(int i=0;i<3;i++)
        {
            var rows=BaseFixture.Expected(i,pending).ToArray();
            Check(rows.Length==new[]{15,72,13}[i] && BaseFixture.Compare(i,rows,pending)==0);
            var final=BaseFixture.Expected(i,done).ToArray();
            Check(final.Length==new[]{15,64,13}[i] && BaseFixture.Compare(i,final,done)==new[]{4,8,5}[i]);
            rows[0][new[]{"Field006","Field082","Field086"}[i]]="changed";
            try { BaseFixture.Compare(i,rows,pending); throw new Exception("drift accepted"); }
            catch(InvalidDataException) { }
        }
        Check(!RunReport.Confirmed(true,RunReport.Confirmation) && !RunReport.Confirmed(false,null) &&
            !RunReport.Confirmed(false,"COMMIT") && RunReport.Confirmed(false,"COMMIT 6 8 6"));
        var reportFolder=Directory.CreateTempSubdirectory();
        try
        {
            var fixture=new ChangeTests();
            fixture.db.Name="sensitive-test-name";
            var result=await fixture.RunToken(await fixture.Permit());
            using(var report=new RunReport(reportFolder.FullName))
            {
                report.Begin(Input.EmpNo,"가상","1/2/1");
                report.Record(result);
                report.Fail(new InvalidOperationException("sensitive-error"));
            }
            var content=File.ReadAllText(Directory.GetFiles(reportFolder.FullName,"*.md",SearchOption.AllDirectories).Single());
            Check(!content.Contains("sensitive-") && content.Contains(result.Id.ToString()) &&
                content.Contains("COMMIT Confirmed") && content.Contains("미검증 또는 미시작"));
        }
        finally { reportFolder.Delete(true); }
        Console.WriteLine("PASS interactive confirmation, interrupted report and privacy");
        Console.WriteLine("PASS Base fixture 15/72/13 -> 15/64/13, changed 4/8/5, drift rejected");
    }

    internal static async Task Run()
    {
        await TargetChecks();
        await Policies();
        Console.WriteLine("PASS change policies");
        Binding();
        Console.WriteLine("PASS change binding and allowlist");
        await Drift();
        Console.WriteLine("PASS change snapshot");
        await ApprovalChecks();
        Console.WriteLine("PASS change approvals and SQL pins");
        await LockBudget();
        await QueueChecks();
        await Transactions();
        Console.WriteLine("PASS change transactions and outcomes");
    }
}
