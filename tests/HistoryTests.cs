using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OperationsLab.Changes;
using OperationsLab.Retirement;

internal static class HistoryTests
{
    private static readonly Target Target=new("0001009","2026-03-31");
    private static void Check(bool value,[System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? message=null)
    {
        if (!value) throw new InvalidDataException(message);
    }
    private static History Open(string file,Action<string>? fault=null) =>
        new(file,"FakeChangeSql",ExecutionKind.Mock){ BeforeSave=fault };
    private static JsonElement Read(object item)=>JsonSerializer.SerializeToElement(item);
    private static async Task<Result> Execute(History history,FakeChangeSql db,Target? input=null,
        Func<bool>? active=null,string? root=null)
    {
        var t=input??Target;
        var scope=new Scope(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),db.Identity,17);
        var lab=new ChangeEngine(root??AppContext.BaseDirectory,TimeProvider.System,new(1),
            ()=>active?.Invoke()==false?null:scope,db.Open,history);
        var view=await lab.Inspect(t,scope.Revision);
        Check(view.View?.EmployeeName=="ignored-display" && view.View.Planned==view.Expected);
        var a=await lab.Approve(view.Token!.Value,t,scope.Revision,true,false);
        var result=await lab.Execute(a.Token!.Value,t,scope.Revision);
        Check(result.Id==a.ExecutionId);
        return result;
    }

    public static void Crash(string folder,string phase)
    {
        var dir=new DirectoryInfo(folder);
        if (dir.Parent?.FullName!=Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !dir.Name.StartsWith("lab-crash-") || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            dir.EnumerateFileSystemInfos().Any()) throw new InvalidDataException();
        var history=Open(Path.Combine(folder,"history.db"),s=>
        {
            if(s!=phase)return;
            Console.WriteLine("checkpoint");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        Execute(history,new()).GetAwaiter().GetResult();
        throw new InvalidOperationException();
    }

    private static async Task KillAt(string phase)
    {
        var folder=Directory.CreateTempSubdirectory("lab-crash-");
        try
        {
            var start=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"OperationsLab.Tests.exe"))
                { UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true };
            start.ArgumentList.Add("history-crash");
            start.ArgumentList.Add(folder.FullName);
            start.ArgumentList.Add(phase);
            using var process=Process.Start(start)!;
            try { Check(await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(12))=="checkpoint"); }
            finally
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
            }
            var history=Open(Path.Combine(folder.FullName,"history.db"));
            var row=Read(history.List(new())).GetProperty("items")[0];
            var expected=phase switch { "Committed"=>"CommittedNeedsReview", "CommitConfirmed"=>"CommitUnknown", _=>"Interrupted" };
            Check(row.GetProperty("state").GetString()==expected && row.GetProperty("pending").GetBoolean());
            if (phase=="Committed") Check(row.GetProperty("deleted").GetInt64()==2);
            else Check(row.GetProperty("deleted").ValueKind==JsonValueKind.Null);
            var db=new FakeChangeSql();
            var blocked=await Execute(history,db,Target with { RetireDate="2026-04-01" });
            Check(blocked.Error==Reason.Pending && db.Begins==0);
            var id=row.GetProperty("id").GetGuid();
            history.Confirm(id,Guid.NewGuid(),new("검토","가상 조회 근거"));
            var evidence=Read(history.Detail(id));
            Check(evidence.GetProperty("state").GetString()==expected && !evidence.GetProperty("pending").GetBoolean());
            if(phase=="Committed")
            {
                var stages=evidence.GetProperty("timeline").EnumerateArray().ToArray();
                Check(stages.Any(x=>x.GetProperty("stage").GetString()=="CommitConfirmed"));
                var proof=stages.Single(x=>x.GetProperty("stage").GetString()=="Validated").GetProperty("detail");
                Check(proof.GetProperty("verified").GetProperty("Days").GetInt32()==2);
                Check(proof.GetProperty("after").GetProperty("Days").GetArrayLength()==0);
            }
            Check((await Execute(history,new())).State==Outcome.Committed);
            Console.WriteLine("PASS killed child before "+phase+" and recovered");
        }
        finally { folder.Delete(true); }
    }

    public static async Task Run()
    {
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            foreach(var kind in new[]{ExecutionKind.Mock,ExecutionKind.SqlServer})
            {
                var file=Path.Combine(folder.FullName,kind+".db");
                var initial=new History(file,"label",kind);
                var pending=await Execute(initial,new(){Fault="commit"});
                Check(pending.State==Outcome.CommitUnknown);
                var journal=new History(file,kind==ExecutionKind.Mock?"label":"changed-label",kind);
                var otherEmployee=await Execute(journal,new(){Number="0001010"},new("0001010",Target.RetireDate));
                Check(kind==ExecutionKind.Mock?otherEmployee.State==Outcome.Committed:
                    otherEmployee.Error==Reason.Pending && otherEmployee.Attempted.Length==0);
                Check((await Execute(journal,new())).Error==Reason.Pending);
                journal.Confirm(pending.Id,Guid.NewGuid(),new("test","manual evidence"));
                Check(!journal.HasPending());
            }
            foreach(var kind in new[]{ExecutionKind.Unknown,(ExecutionKind)77})
            {
                try { _=new History(Path.Combine(folder.FullName,"invalid.db"),"label",kind); throw new InvalidDataException(); }
                catch(InvalidOperationException) { }
            }
            Console.WriteLine("PASS explicit SQL module pending across labels, Mock employee policy, unknown denied");
            foreach(var stage in new[]{"Requested","Running","Validated","CommitPending","CommitConfirmed"})
            {
                var file=Path.Combine(folder.FullName,stage+".db");
                var history=Open(file,s=>
                {
                    if (s==stage || (stage=="CommitConfirmed" && s=="Committed")) throw new IOException("disk full fixture");
                });
                var db=new FakeChangeSql();
                var result=await Execute(history,db);
                if(stage is "Requested" or "Running")
                    Check(result.Error==Reason.HistoryFailure && db.Writes.Count==0);
                else if(stage=="CommitConfirmed")
                {
                    Check(result.HistoryFailed && result.FinalHistoryFailed && result.Commit==Resolution.Confirmed && db.Rollbacks==0);
                    Check((await Execute(Open(file),new())).Error==Reason.Pending);
                }
                else Check(result.State==Outcome.RolledBack && db.Commits==0 && db.Rollbacks==1);
            }
            var transient=Open(Path.Combine(folder.FullName,"transient.db"),s=>{if(s=="CommitConfirmed")throw new IOException();});
            var durable=await Execute(transient,new());
            Check(durable.HistoryFailed && !durable.FinalHistoryFailed && durable.Commit==Resolution.Confirmed);
            Check(!Read(transient.Detail(durable.Id)).GetProperty("pending").GetBoolean());
            bool sessionActive=true;
            var early=Open(Path.Combine(folder.FullName,"early.db"),s=>{ if(s=="Running")sessionActive=false; });
            var stopped=await Execute(early,new(),active:()=>sessionActive);
            Check(stopped.Attempted.Length==0 && Read(early.Detail(stopped.Id)).GetProperty("state").GetString()=="StoppedBeforeDml");
            Console.WriteLine("PASS durable checkpoints / simulated disk full");
            bool active=true;
            var revocation=Open(Path.Combine(folder.FullName,"revoke.db"),s=>{ if(s=="Validated")active=false; });
            var revoked=await Execute(revocation,new(),active:()=>active);
            Check(revoked.Rollback==Resolution.Confirmed && revoked.Commit==Resolution.NotRequested);
            var source=Directory.CreateDirectory(Path.Combine(folder.FullName,"copy"));
            foreach(var sub in new[]{"Retirement/Sql","Infrastructure/SqlServer",""})
            {
                var dest=Directory.CreateDirectory(Path.Combine(source.FullName,sub));
                foreach(var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory,sub),"*.sql"))
                    File.Copy(file,Path.Combine(dest.FullName,Path.GetFileName(file)));
            }
            var archive=Open(Path.Combine(folder.FullName,"archive.db"));
            var original=await Execute(archive,new(),root:source.FullName);
            var sqlFile=Path.Combine(source.FullName,"Retirement/Sql/UpdateAccount.sql");
            var originalText=File.ReadAllText(sqlFile);
            File.AppendAllText(sqlFile," ");
            Check(Read(archive.Detail(original.Id)).GetProperty("request").GetProperty("Sql")
                .GetProperty("Commands")[2].GetProperty("Text").GetString()==originalText);
            Console.WriteLine("PASS session revocation during execution and original SQL retention");
            var path=Path.Combine(folder.FullName,"db.db");
            var dbHistory=Open(path);
            using(var other=new SqliteConnection("Data Source="+path+";Pooling=False"))
            {
                other.Open();
                using var tx=other.BeginTransaction();
                var db=new FakeChangeSql();
                Check((await Execute(dbHistory,db)).Error==Reason.HistoryFailure && db.Writes.Count==0);
            }
            var corrupt=Path.Combine(folder.FullName,"corrupt.db");
            File.WriteAllText(corrupt,new string('X',1024));
            try { Open(corrupt);throw new InvalidDataException(); } catch(SqliteException){}
            var both=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>Task.Run(()=>Execute(dbHistory,new(){Fault="commit"}))));
            Check(both.Count(r=>r.State==Outcome.CommitUnknown)==1 && both.Count(r=>r.State==Outcome.Blocked)==1);
            var first=both.Single(r=>r.State==Outcome.CommitUnknown);
            var snapshot=Read(dbHistory.Detail(first.Id)).GetProperty("request").GetProperty("Sql");
            var saved=snapshot.GetProperty("Commands")[0];
            Check(saved.GetProperty("Text").GetString()==File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Retirement/Sql/UpdateEmployee.sql")));
            Check(saved.GetProperty("Parameters")[1].GetString()!.Contains("Decimal(8,0)"));
            dbHistory.Confirm(first.Id,Guid.NewGuid(),new("<b>test</b>","test ' query"));
            await Task.WhenAll(Enumerable.Range(0,21).Select(i=>Task.Run(()=>
            {
                string number=(7000000+i).ToString();
                return Execute(dbHistory,new(){Fault="DeleteAttendance",Number=number},Target with { EmpNo=number });
            })));
            Check(Read(dbHistory.List(new())).GetProperty("items").GetArrayLength()==20);
            Check(Read(dbHistory.List(new(Page:2))).GetProperty("items").GetArrayLength()==3);
            Check(Read(dbHistory.List(new(Employee:"' OR 1=1 --"))).GetProperty("items").GetArrayLength()==0);
            Check(Read(dbHistory.List(new(State:"RolledBack"))).GetProperty("totals")[0].GetInt32()==21);
            var contents=System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path));
            Check(!contents.Contains("ignored-sensitive") && !contents.Contains("ignored-display") && !contents.Contains("Fingerprint"));
            Check(Read(Open(path).Detail(first.Id)).GetProperty("request").GetProperty("Sql").GetRawText()==snapshot.GetRawText());
            Console.WriteLine("PASS SQLite contention, corruption, unique guard, privacy, evidence, pagination");
            foreach(var stage in new[]{"Running","Validated","CommitPending","CommitConfirmed","Committed"}) await KillAt(stage);
        }
        finally { folder.Delete(true); }
    }
}
