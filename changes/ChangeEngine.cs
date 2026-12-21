using Microsoft.Data.SqlClient;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Retirement;

namespace OperationsLab.Changes;

internal enum Outcome
{
    Ready, WarningRequired, Approved, Blocked, Refresh, Committed, RolledBack,
    CommittedReadFailed, CommitUnknown, RollbackUnknown
}
internal enum Resolution { NotRequested, Confirmed, Unknown }
internal enum FailureKind { SqlError, UnexpectedResult, InvalidMeter, CountMismatch, GoalMismatch }

// Supplied only by the server session owner. Current must return null after logout/disconnect.
internal sealed record Scope(Guid Actor, Guid Session, Guid Revision, ServerIdentity Identity, int Timeout);
internal sealed record Preview(Outcome State, Guid? Token, Counts? Expected, Decision? Policy, Reason? Error,
    Review? View=null, Guid? ExecutionId=null)
{
    internal int? SqlErrorNumber { get; init; }
    internal WritePreview? ExecutionSql { get; init; }
}
internal sealed record Measurement(string File, long Affected);
internal sealed record Result(Guid Id, DateTimeOffset Started, DateTimeOffset Ended, Guid? Actor,
    ServerIdentity? Server, Guid Revision, Target Target, Bindings? Parameters, string? SourceHash,
    Counts? Expected, Measurement[] Measured, Counts? Verified, Rows? Before, Rows? After, Rows? Final,
    bool WarningConfirmed, Outcome State, Resolution Commit, Resolution Rollback, Reason? Error, Decision? Policy)
{
    internal FailureKind? Failure { get; init; }
    internal int? SqlErrorNumber { get; init; }
    public double QueueMs { get; init; }
    public bool HistoryFailed { get; init; }
    public bool FinalHistoryFailed { get; init; }
    public string[] Attempted { get; init; } = [];
    public string Module => Plan.Module;
    public string Version => Plan.Version;
    public string? Guidance => State is Outcome.CommitUnknown or Outcome.RollbackUnknown or Outcome.CommittedReadFailed
        ? "재실행하지 말고 SQL Server의 현재 상태와 실행 결과를 직접 확인하세요." : null;
}

// One instance per authenticated session. The same gate must guard session/configuration changes.
// No HTTP endpoint, dependency injection registration or runtime mode switch in the web application.
internal sealed class ChangeEngine(string root, TimeProvider clock, SemaphoreSlim gate,
    Func<Scope?> current, Func<Scope, Plan, CancellationToken, Task<IChangeConnection>> open, History? history=null)
{
    // The host must resolve credentials from the same live session and revision under its gate.
    // No credentials are copied into a ticket or a result.
    internal static ChangeEngine ForSqlServer(string root, TimeProvider clock, SemaphoreSlim gate,
        Func<Scope?> current, Func<Scope, SaveSettings> resolve, History history, Action<string,double>? timings=null) =>
        new(root, clock, gate, current, (scope, plan, ct) =>
        {
            var input = resolve(scope);
            if (history.Kind != ExecutionKind.SqlServer || !LabTarget.Accepts(scope.Identity) ||
                input.Settings.CommandTimeout != scope.Timeout) throw new InvalidOperationException();
            return ChangeConnection.Open(input.Settings, input.Password, plan, ct);
        }, history ?? throw new ArgumentNullException(nameof(history))) { Timings=timings };

    private sealed record Ticket(Scope Scope, Target Target, Plan Plan, Field[] Schema, Rows Snapshot,
        DateTimeOffset Expires, bool Warning, bool Approved = false, bool WarningConfirmed = false, Guid ExecutionId=default, long Generation=0);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid,Ticket> tickets = new();

    // Shared by all IT engines in this process. Inspection and approval never enter it.
    private static readonly SemaphoreSlim execution = new(1,1);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);
    private long generation;
    private sealed class Request : IDisposable
    {
        internal readonly CancellationTokenSource Stop = new();
        internal volatile string Stage = "Waiting";
        internal bool Cancel()
        {
            lock(this)
            {
                if(Stage!="Waiting") return false;
                Stage="Cancelling";
                Stop.Cancel();
                return true;
            }
        }
        public void Dispose() { lock(this) { Stage="Done"; Stop.Dispose(); } }
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid,Request> active=new();
    internal string? Progress(Guid id)=>active.TryGetValue(id,out var r)?r.Stage:null;
    internal bool CancelWait(Guid id)=>active.TryGetValue(id,out var r) && r.Cancel();

    private Scope Require(Guid revision)
    {
        var scope = current();
        if (scope == null || scope.Actor == Guid.Empty || scope.Session == Guid.Empty ||
            revision == Guid.Empty || scope.Revision != revision || scope.Identity.Database != SqlCatalog.Database ||
            string.IsNullOrWhiteSpace(scope.Identity.Server) || scope.Timeout is < 1 or > 3600)
            throw new InvalidOperationException();
        return scope;
    }

    private bool Valid(Ticket t, Target target, Guid revision) =>
        t.Target == target && t.Scope == Require(revision) && t.Expires > clock.GetUtcNow();

    private Guid Add(Ticket ticket)
    {
        var key = Guid.NewGuid();
        if(!tickets.TryAdd(key,ticket with {Generation=generation})) throw new InvalidOperationException();
        return key;
    }

    private async Task Identify(ISqlSession db, Scope scope, CancellationToken ct)
    {
        var checks = new Checks(Path.Combine(root, "Infrastructure", "SqlServer"));
        if (await checks.Identify(db, scope.Timeout, ct) != scope.Identity) throw new InvalidDataException();
    }

    internal async Task<Preview> Inspect(Target target, Guid revision, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        Reason reason = Reason.InvalidSession;
        try
        {
            // New input supersedes any pending approval for this workflow.
            generation++;
            tickets.Clear();
            var scope = Require(revision);
            reason = Reason.SqlChanged;
            var plan = new Plan(root, target);
            reason = Reason.Identity;
            await using var db = await open(scope, plan, ct);
            await Identify(db, scope, ct);
            reason = Reason.Schema;
            var schema = await WriteSchema.Check(db, plan, scope.Timeout, ct);
            var columns = schema.Select(f => f.Info).ToArray();
            for (int i = 0; i < 3; ++i)
            {
                using var check = plan.Command(i, true, columns, scope.Timeout);
            }
            reason = Reason.Query;
            var rows = await Rows.Read(db, plan, columns, scope.Timeout, ct);
            var decision = Policy.Evaluate(target, rows);
            var display = new Snapshot(rows.People.Select(p=>new Hr(p.Field002,p.Field025,p.Field026,p.Field029)).ToArray(),
                rows.Days.OrderByDescending(d=>d.Key.Field050,StringComparer.Ordinal).Select(d=>new Attendance(d.Key.Field052,d.Key.Field050)).ToArray(),
                rows.Accounts.ToArray(),null);
            var status=decision.Blocks is [{ Code:Reason.Completed }] ? "completed" :
                !decision.Allowed ? "blocked" : decision.Warning==null ? "ready" : "warning";
            Review View(Guid? key) => new Review(target,display,status,
                decision.Warning?.Message ?? string.Join(" ",decision.Blocks.Select(b=>b.Message)),rows.Counts,key,
                plan.Display(history?.EnvironmentName ?? "FakeChangeSql"))
                { EmployeeName=rows.People.Length==1 ? rows.People[0].Name : null };
            if (!decision.Allowed) return new(Outcome.Blocked, null, rows.Counts, decision, decision.Blocks[0].Code,View(null)) { ExecutionSql = plan.DescribeWrites(schema, scope.Timeout) };
            if (scope != Require(revision)) throw new InvalidOperationException();
            bool warn = decision.Warning != null;
            var token = Add(new(scope, target, plan, schema, rows, clock.GetUtcNow().AddMinutes(15), warn));
            return new(warn ? Outcome.WarningRequired : Outcome.Ready, token, rows.Counts, decision, null,View(token)) { ExecutionSql = plan.DescribeWrites(schema, scope.Timeout) };
        }
        catch (Exception ex)
        {
            tickets.Clear();
            return new(Outcome.Refresh, null, null, null, Error(ex, reason)) { SqlErrorNumber=(ex as SqlException)?.Number };
        }
        finally { gate.Release(); }
    }

    internal async Task Cancel(Guid token)
    {
        await gate.WaitAsync();
        try { tickets.TryRemove(token,out _); }
        finally { gate.Release(); }
    }

    internal async Task<Preview> Approve(Guid token, Target target, Guid revision, bool confirmed,
        bool warningConfirmed, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!tickets.TryRemove(token, out var ticket) || ticket.Approved || !Valid(ticket, target, revision))
                return new(Outcome.Refresh, null, null, null, Reason.Stale);
            if (!confirmed) return new(Outcome.Blocked, null, null, null, Reason.Confirmation);
            if (ticket.Warning && !warningConfirmed)
                return new(Outcome.WarningRequired, null, null, Policy.Evaluate(target, ticket.Snapshot), Reason.RemainingDays);
            var plan = new Plan(root,target);
            var scope = ticket.Scope;
            await using var db = await open(scope,plan,ct);
            await Identify(db,scope,ct);
            var fields = await WriteSchema.Check(db,plan,scope.Timeout,ct);
            if (!fields.SequenceEqual(ticket.Schema)) throw new InvalidDataException();
            var rows = await Rows.Read(db,plan,fields.Select(f=>f.Info).ToArray(),scope.Timeout,ct);
            if (!ticket.Snapshot.Matches(rows) || !Valid(ticket,target,revision)) throw new InvalidDataException();
            var id=Guid.NewGuid();
            var permit = Add(ticket with { Approved = true, WarningConfirmed = ticket.Warning && warningConfirmed, ExecutionId=id });
            return new(Outcome.Approved, permit, ticket.Snapshot.Counts, null, null, ExecutionId:id);
        }
        catch (Exception ex) { return new(Outcome.Refresh, null, null, null, Reason.Stale) { SqlErrorNumber=(ex as SqlException)?.Number }; }
        finally { gate.Release(); }
    }

    private static Reason Error(Exception ex, Reason phase) => ex switch
    {
        OperationCanceledException => Reason.Cancelled,
        SqlException { Number: 1205 } => Reason.Deadlock,
        SqlException { Number: 1222 } => Reason.LockTimeout,
        TimeoutException or SqlException { Number: -2 } => Reason.Timeout,
        _ => phase
    };

    private sealed class MeterException(FailureKind kind) : Exception
    {
        internal FailureKind Kind { get; } = kind;
    }

    internal Action<string,double>? Timings { get; init; }
    private void Elapsed(string step,long start) =>
        Timings?.Invoke(step,System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);

    private static async Task<long> Measure(IChangeConnection db, SqlCommand cmd, CancellationToken ct)
    {
        await using var r = await db.ReadAsync(cmd, ct);
        if (r.FieldCount != 3 || r.GetName(0) != "LabAffected" || r.GetName(1) != "LabState" ||
            r.GetName(2) != "LabDepth") throw new MeterException(FailureKind.UnexpectedResult);
        if (!await r.ReadAsync(ct)) throw new MeterException(FailureKind.InvalidMeter);
        long rows = r.GetInt64(0);
        if (rows < 0 || Convert.ToInt32(r.GetValue(1)) != 1 || r.GetInt32(2) != 1 ||
            await r.ReadAsync(ct)) throw new MeterException(FailureKind.InvalidMeter);
        if (await r.NextResultAsync(ct)) throw new MeterException(FailureKind.UnexpectedResult);
        return rows;
    }

    internal async Task<Result> Execute(Guid token, Target target, Guid revision, CancellationToken ct = default, SemaphoreSlim? sessionGate=null)
    {
        var id = Guid.NewGuid();
        var started = clock.GetUtcNow();
        Ticket? approved = null;
        Scope? scope = null;
        Rows? before = null, after = null, final = null;
        Decision? policy = null;
        Counts? verified = null;
        List<Measurement> measured = [];
        Resolution commit = Resolution.NotRequested, rollback = Resolution.NotRequested;
        List<string> attempted=[];
        bool recorded=false, lost=false;
        FailureKind? failure = null;
        int? sqlErrorNumber = null;
        double queueMs=0;
        Result Finish(Outcome state, Reason? error = null)
        {
            var result = new Result(id, started, clock.GetUtcNow(),
            scope?.Actor, scope?.Identity, revision, target, approved?.Plan.Values, approved?.Plan.SourceHash,
            approved?.Snapshot.Counts, measured.ToArray(), verified, before, after, final,
            approved?.WarningConfirmed == true, state, commit, rollback, error, policy) { QueueMs=queueMs, Attempted=attempted.ToArray(), HistoryFailed=lost, Failure=failure, SqlErrorNumber=sqlErrorNumber };
            if (recorded)
            {
                try { history!.Finish(result); }
                catch { return result with { HistoryFailed=true, FinalHistoryFailed=true }; }
            }
            return result;
        }

        // Claim atomically without waiting behind an executing request. Recheck generation under gate.
        var start=System.Diagnostics.Stopwatch.GetTimestamp();
        if(!tickets.TryRemove(token,out var t) || !t.Approved) return Finish(Outcome.Blocked,Reason.Stale);
        id=t.ExecutionId;
        using var request=new Request();
        if(!active.TryAdd(id,request)) return Finish(Outcome.Blocked,Reason.Stale);
        bool acquired=false,sessionHeld=false,engineHeld=false;
        IChangeConnection? db = null;
        bool began = false;
        var phase = Reason.InvalidSession;
        try
        {
            using(var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,request.Stop.Token))
            {
                TimeSpan ElapsedWait()=>System.Diagnostics.Stopwatch.GetElapsedTime(start);
                async Task<bool> Take(SemaphoreSlim resource)
                {
                    var left=WaitLimit-ElapsedWait();
                    return left>TimeSpan.Zero && await resource.WaitAsync(left,linked.Token);
                }
                try
                {
                    acquired=await Take(execution);
                    if(acquired && sessionGate!=null) sessionHeld=await Take(sessionGate);
                    if(acquired && (sessionGate==null || sessionHeld)) engineHeld=await Take(gate);
                }
                catch(OperationCanceledException) when(linked.IsCancellationRequested) { }
                lock(request)
                {
                    queueMs=ElapsedWait().TotalMilliseconds;
                    if(linked.IsCancellationRequested) return Finish(Outcome.Blocked,Reason.WaitCancelled);
                    if(!engineHeld || queueMs>=WaitLimit.TotalMilliseconds) return Finish(Outcome.Blocked,Reason.WaitTimeout);
                    request.Stage="Checking";
                }
            }
            scope = Require(revision);
            if(t.Generation!=generation) return Finish(Outcome.Refresh,Reason.Stale);
            if (t.Expires <= clock.GetUtcNow()) return Finish(Outcome.Refresh, Reason.Expired);
            if (!Valid(t, target, revision)) return Finish(Outcome.Refresh, Reason.Stale);
            approved = t;
            id=t.ExecutionId;
            if (history != null)
            {
                phase=Reason.HistoryFailure;
                if (!history.Request(new(id,started,scope,target,t.Snapshot.Counts,t.Snapshot,t.WarningConfirmed,
                    t.Plan.Evidence(t.Schema,scope.Timeout)))) return Finish(Outcome.Blocked,Reason.Pending);
                recorded=true;
            }
            ct.ThrowIfCancellationRequested();
            phase = Reason.SqlChanged;
            var plan = new Plan(root, target);
            if (plan.Values != t.Plan.Values || plan.SourceHash != t.Plan.SourceHash)
                return Finish(Outcome.Refresh, phase);
            phase = Reason.Identity;
            db = await open(scope, plan, ct);
            await Identify(db, scope, ct);
            phase = Reason.Schema;
            var timeout = scope.Timeout;
            var fields = await WriteSchema.Check(db, plan, timeout, ct);
            if (!fields.SequenceEqual(t.Schema)) return Finish(Outcome.Refresh, phase);
            var columns = fields.Select(f => f.Info).ToArray();
            phase=Reason.HistoryFailure;
            history?.Record(id,"Running",new { Started=clock.GetUtcNow() });
            phase=Reason.Query;
            await db.Begin(ct);
            began = true;
            var tick=System.Diagnostics.Stopwatch.GetTimestamp();
            before = await Rows.Read(db, plan, columns, timeout, ct);
            Elapsed("transactionRead",tick);
            phase = Reason.Schema;
            if (!(await WriteSchema.Check(db, plan, timeout, ct)).SequenceEqual(fields)) throw new InvalidDataException();
            policy = Policy.Evaluate(target, before);
            phase = Reason.Stale;
            if (!policy.Allowed || !t.Snapshot.Matches(before) || !Valid(t, target, revision) ||
                (policy.Warning != null) != t.WarningConfirmed)
                throw new InvalidDataException();

            request.Stage="Processing";
            int[] expected = [1, t.Snapshot.Days.Length, 1];
            string[] files = ["UpdateEmployee.sql", "DeleteAttendance.sql", "UpdateAccount.sql"];
            for (int i = 0; i < 3; ++i)
            {
                ct.ThrowIfCancellationRequested();
                phase = Reason.AffectedRows;
                using var cmd = plan.Command(i, true, columns, timeout);
                attempted.Add(files[i]);
                tick=System.Diagnostics.Stopwatch.GetTimestamp();
                var actual = await Measure(db, cmd, ct);
                Elapsed(files[i],tick);
                measured.Add(new(files[i], actual));
                if (actual != expected[i])
                {
                    failure = FailureKind.CountMismatch;
                    throw new InvalidDataException();
                }
            }
            phase = Reason.Goal;
            after = await Rows.Read(db, plan, columns, timeout, ct);
            if (!Policy.Goal(target, t.Snapshot, after))
            {
                failure = FailureKind.GoalMismatch;
                throw new InvalidDataException();
            }
            verified = before.Counts;
            phase = Reason.InvalidSession;
            if (!Valid(t, target, revision)) throw new InvalidOperationException();
            ct.ThrowIfCancellationRequested();
            phase=Reason.HistoryFailure;
            history?.Record(id,"Validated",new { before,after,measured,verified,attempted });
            history?.Record(id,"CommitPending",new { });
            ct.ThrowIfCancellationRequested();
            phase=Reason.InvalidSession;
            if (!Valid(t,target,revision)) throw new InvalidOperationException();
            commit = Resolution.Unknown;
            tick=System.Diagnostics.Stopwatch.GetTimestamp();
            await db.Commit();
            commit = Resolution.Confirmed;
            Elapsed("commit",tick);
            try { history?.Record(id,"CommitConfirmed",new { commit },deleted:measured[1].Affected); }
            catch { lost=true; }
            await Identify(db, scope, ct);
            final = await Rows.Read(db, plan, columns, timeout, ct);
            if (!Policy.Goal(target, t.Snapshot, final)) throw new InvalidDataException();
            return Finish(Outcome.Committed);
        }
        catch (Exception ex)
        {
            if (commit == Resolution.Confirmed) return Finish(Outcome.CommittedReadFailed, Reason.FinalRead);
            if (commit == Resolution.Unknown) return Finish(Outcome.CommitUnknown, Reason.CommitUnknown);
            if (ex is SqlException sqlError)
            {
                failure = FailureKind.SqlError;
                sqlErrorNumber = sqlError.Number;
            }
            if (ex is MeterException meterError) failure = meterError.Kind;
            // SqlClient may surface a client attention as SqlException instead of cancellation.
            // Keep the provider number and the rollback result independently.
            var reason = ct.IsCancellationRequested && ex is SqlException { Number: 0 } attention &&
                attention.Errors.Cast<SqlError>().All(e=>e.Number==0 && e.Class==11)
                ? Reason.Cancelled : Error(ex, phase);
            if (!began) return Finish(Outcome.Refresh, reason);
            rollback = Resolution.Unknown;
            try { await db!.Rollback(); }
            catch { return Finish(Outcome.RollbackUnknown, reason); }
            rollback = Resolution.Confirmed;
            return Finish(Outcome.RolledBack, reason);
        }
        finally
        {
            // Disposal cannot establish or reverse a commit acknowledgement.
            try { if (db != null) await db.DisposeAsync(); }
            catch { /* Keep the explicit transaction outcome. */ }
            if(engineHeld) gate.Release();
            if(sessionHeld) sessionGate!.Release();
            active.TryRemove(id,out _);
            if(acquired) execution.Release();
        }
    }
}
