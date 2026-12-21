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
    TestRoutes.Map(app,folder,ExecutionKind.Mock,"FakeChangeSql","fixture",Lab.Scenarios,
        Lab.Scenarios.Select((_,i)=>(9901001+i).ToString()).ToArray(),true,
        (user,sessions,history)=>new Lab(user,sessions,history).Engine);
});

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
}
