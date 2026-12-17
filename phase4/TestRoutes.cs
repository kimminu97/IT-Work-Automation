using System.Globalization;
using System.Runtime.CompilerServices;
using OperationsLab.Changes;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Security;
using OperationsLab.Retirement;

internal static class TestRoutes
{
    internal static void Map(WebApplication app,string folder,string environment,string server,
        string[] scenarios,string[] numbers,bool canReset,Func<LoginSession,Sessions,History,ChangeEngine> factory)
    {
        var history = new History(Path.Combine(folder,"history.db"),environment);
        var sessions = app.Services.GetRequiredService<Sessions>();
        var engines = new ConditionalWeakTable<LoginSession,ChangeEngine>();
        ChangeEngine Get(LoginSession session) => engines.GetValue(session,s=>factory(s,sessions,history));
        foreach (var filename in new[]{"screen.js","history.js","phase.css"})
            app.MapGet(filename=="screen.js"?"/app.js":"/"+filename,()=>Results.File(Path.Combine(AppContext.BaseDirectory,filename),
                filename.EndsWith(".css")?"text/css":"text/javascript"));
        app.MapGet("/api/test", (LoginSession s)=>new { s.Lab.Revision,scenarios,numbers,environment=history.EnvironmentName,server,database=SqlCatalog.Database,canReset });
        if (canReset) app.MapPost("/api/test/reset",(LoginSession s)=>
        {
            s.Lab.Disconnect();
            engines.Remove(s);
            return new { s.Lab.Revision };
        });
        app.MapPost("/api/test/inspect",async (LoginSession s,Query q,CancellationToken ct)=>
        {
            var p=await Get(s).Inspect(q.Target,q.Revision,ct);
            return new { p.View,p.ExecutionSql,state=p.State.ToString(),error=p.Error?.ToString(),
                blocks=p.Policy?.Blocks.Select(b=>new { code=b.Code.ToString(),b.Message }),
                p.Policy?.Duplicates, diagnostic=Diagnostic(p.Policy?.Duplicates),server,database=SqlCatalog.Database };
        });
        app.MapPost("/api/test/cancel",async (LoginSession s,Cancel c)=>
        {
            await Get(s).Cancel(c.Token);
            return new { invalidated=true };
        });
        app.MapPost("/api/test/approve",async (LoginSession s,Confirm c,CancellationToken ct)=>
        {
            var p=await Get(s).Approve(c.Token,c.Target,c.Revision,c.Confirmed,c.WarningConfirmed,ct);
            return new { state=p.State.ToString(),p.Token,p.ExecutionId };
        });
        app.MapPost("/api/test/execute",async (LoginSession s,Run r)=>
        {
            var result=await Get(s).Execute(r.Token,r.Target,r.Revision,CancellationToken.None);
            return new { result.Id,state=result.State.ToString(),error=result.Error?.ToString(),result.HistoryFailed,result.FinalHistoryFailed, dmlAttempted=result.Attempted.Length>0,
                commit=result.Commit.ToString(),rollback=result.Rollback.ToString(),result.Guidance,result.Measured,result.Verified,result.Expected };
        });
        app.MapPost("/api/history",(Filter filter)=>history.List(filter));
        app.MapGet("/api/history/{id:guid}",(Guid id)=>history.Detail(id));
        app.MapPost("/api/history/{id:guid}/confirm",(Guid id,Confirmation input,LoginSession s)=>
        {
            history.Confirm(id,s.Owner,input);
            return history.Detail(id);
        });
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

sealed record Query(Target Target,Guid Revision);
sealed record Cancel(Guid Token);
sealed record Confirm(Guid Token, Target Target, Guid Revision, bool Confirmed, bool WarningConfirmed);
sealed record Run(Guid Token,Target Target,Guid Revision);
sealed class Offline : ISqlConnectionFactory
{
    public Task<ISqlSession> OpenAsync(SqlServerSettings settings,string? password,string initialCatalog,CancellationToken ct)
        => throw new InvalidOperationException();
}
