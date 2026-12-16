using System.Globalization;
using System.Runtime.CompilerServices;
using OperationsLab.Changes;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Security;
using OperationsLab.Retirement;

var automated = args.Length==2 && args[0]=="--test-pipe" && Guid.TryParseExact(args[1],"N",out _);
if (args.Length!=0 && !automated) return 1;
var temp = Path.Combine(Path.GetTempPath(),automated ? "Phase4-"+args[1] : "ITOperationsLab-Phase4-Fake");
Environment.SetEnvironmentVariable("LOCALAPPDATA",temp);
return await LabHost.RunAsync([],url=>
{
    if (automated)
    {
        using var pipe = new System.IO.Pipes.NamedPipeServerStream("phase4-"+args[1],System.IO.Pipes.PipeDirection.Out,1,
            System.IO.Pipes.PipeTransmissionMode.Byte,System.IO.Pipes.PipeOptions.Asynchronous|System.IO.Pipes.PipeOptions.CurrentUserOnly);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
        pipe.Write(System.Text.Encoding.UTF8.GetBytes(url));
        return;
    }
    using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url){ UseShellExecute=true });
}, new Offline(), (app,folder)=>
{
    var history = new History(Path.Combine(folder,"history.db"),"FakeChangeSql");
    var sessions = app.Services.GetRequiredService<Sessions>();
    var engines = new ConditionalWeakTable<LoginSession,Lab>();
    Lab Get(LoginSession session) => engines.GetValue(session,s=>new Lab(s,sessions,history));
    foreach (var filename in new[]{"screen.js","history.js","phase.css"})
        app.MapGet(filename=="screen.js"?"/app.js":"/"+filename,()=>Results.File(Path.Combine(AppContext.BaseDirectory,filename),
            filename.EndsWith(".css")?"text/css":"text/javascript"));
    app.MapGet("/api/test", (LoginSession s)=>new { s.Lab.Revision,Lab.Scenarios });
    app.MapPost("/api/test/reset",(LoginSession s)=>
    {
        s.Lab.Disconnect();
        engines.Remove(s);
        return new { s.Lab.Revision };
    });
    app.MapPost("/api/test/inspect",async (LoginSession s,Query q,CancellationToken ct)=>
    {
        var p=await Get(s).Engine.Inspect(q.Target,q.Revision,ct);
        return new { p.View,state=p.State.ToString(),error=p.Error?.ToString(),
            blocks=p.Policy?.Blocks.Select(b=>new { code=b.Code.ToString(),b.Message }),
            p.Policy?.Duplicates, diagnostic=Lab.Diagnostic(p.Policy?.Duplicates),server="fixture",database="LocalDatabase" };
    });
    app.MapPost("/api/test/cancel",async (LoginSession s,Cancel c)=>
    {
        await Get(s).Engine.Cancel(c.Token);
        return new { invalidated=true };
    });
    app.MapPost("/api/test/approve",async (LoginSession s,Confirm c,CancellationToken ct)=>
    {
        var p=await Get(s).Engine.Approve(c.Token,c.Target,c.Revision,c.Confirmed,c.WarningConfirmed,ct);
        return new { state=p.State.ToString(),p.Token,p.ExecutionId };
    });
    app.MapPost("/api/test/execute",async (LoginSession s,Run r)=>
    {
        var result=await Get(s).Engine.Execute(r.Token,r.Target,r.Revision,CancellationToken.None);
        return new { result.Id,state=result.State.ToString(),error=result.Error?.ToString(),result.HistoryFailed,
            commit=result.Commit.ToString(),rollback=result.Rollback.ToString(),result.Guidance,result.Measured,result.Verified,result.Expected };
    });
    app.MapPost("/api/history",(Filter filter)=>history.List(filter));
    app.MapGet("/api/history/{id:guid}",(Guid id)=>history.Detail(id));
    app.MapPost("/api/history/{id:guid}/confirm",(Guid id,Confirmation input,LoginSession s)=>
    {
        history.Confirm(id,s.Owner,input);
        return history.Detail(id);
    });
});

sealed record Query(Target Target,Guid Revision);
sealed record Cancel(Guid Token);
sealed record Confirm(Guid Token, Target Target, Guid Revision, bool Confirmed, bool WarningConfirmed);
sealed record Run(Guid Token,Target Target,Guid Revision);
sealed class Offline : ISqlConnectionFactory
{
    public Task<ISqlSession> OpenAsync(SqlServerSettings settings,string? password,string initialCatalog,CancellationToken ct)
        => throw new InvalidOperationException();
}

internal sealed class Lab
{
    public static string[] Scenarios => ["정상 재직","근태 0건","퇴사 후 잔여 근태","기존 퇴사일 불일치","계정 없음",
        "회사·매장 중복","복수 차단","처리 완료","인사 중복","계정 중복","인사 없음","인사 변경 실패","삭제 실패",
        "계정 변경 실패","건수 불일치","목표 불일치","COMMIT 불명확","ROLLBACK 불명확","최종 조회 실패"];
    public ChangeEngine Engine { get; }
    private readonly Dictionary<string,FakeChangeSql> data = new();
    public Lab(LoginSession user,Sessions sessions,History history)
    {
        var scope=new Scope(user.Owner,Guid.NewGuid(),user.Lab.Revision,new("fixture","v1","LocalDatabase"),17);
        // Access.Protect already owns Lab.Gate. The inner gate is engine-local only.
        Engine=new(AppContext.BaseDirectory,TimeProvider.System,new(1,1),
            ()=>sessions.Current(user)!=null && user.Lab.Revision==scope.Revision ? scope:null,
            (s,p,ct)=>
            {
                var number=p.Values.EmpNo;
                if (!data.TryGetValue(number,out var db)) data[number]=db=Sample(number);
                return db.Open(s,p,ct);
            },history);
    }

    private static FakeChangeSql Sample(string number)
    {
        var db=new FakeChangeSql { Number=number, Name="가상 사원", Cancel=null };
        var d=db.Data;
        var n=Array.FindIndex(Scenarios.Select((_,i)=>(9901001+i).ToString()).ToArray(),x=>x==number)+1;
        switch(n)
        {
            case 2: db.Data=d with { Days=[] }; break;
            case 3: db.Data=d with { Code="71",Date=20260331 }; break;
            case 4: db.Data=d with { Code="71" }; break;
            case 5: db.Users=0; break;
            case 6: case 7:
                db.Data=d with { Code="71",Date=20260331,Days=[..d.Days,d.Days[2] with { Store="001235" },d.Days[3] with { Company="B" }] };
                if (n==7) db.Users=0;
                break;
            case 8: db.Data=d with { Code="71",Date=20260331,Days=[],Department="      ",Main="",Use="N" }; break;
            case 9: db.Hr=2; break;
            case 10: db.Users=2; break;
            case 11: case 0: db.Hr=db.Users=0; db.Data=d with { Days=[] }; break;
            case >=12: db.Fault=new[]{"UpdateEmployee","DeleteAttendance","UpdateAccount","count","goal","commit","rollback","final"}[n-12]; break;
        }
        return db;
    }

    internal static string? Diagnostic(Duplicate[]? duplicates)
    {
        if (duplicates is not { Length:>0 }) return null;
        var numbers=duplicates.SelectMany(d=>d.Keys).Select(k=>k.Field052).Distinct().ToArray();
        if (numbers.Length!=1 || numbers[0].Any(char.IsControl) ||
            duplicates.Any(d=>!DateOnly.TryParseExact(d.Date,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))) return null;
        var literal=numbers[0].Replace("'","''");
        return $"SELECT *\nFROM LocalDatabase.dbo.Attendance\nWHERE Field052 = '{literal}'\n  AND Field050 IN ({string.Join(", ",duplicates.Select(d=>d.Date))})\nORDER BY Field050 DESC, Field049, Field051;";
    }
}
