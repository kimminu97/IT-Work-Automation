using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;
using OperationsLab.Retirement;

namespace OperationsLab.Changes;

internal sealed record Entry(Guid Id, DateTimeOffset Requested, Scope Scope, Target Target, Counts Expected,
    Rows Snapshot, bool WarningConfirmed, object Sql);
internal sealed record Filter(string? From=null, string? To=null, string? Employee=null,
    string? Job=null, string? Environment=null, string? State=null, int Page=1);
internal sealed record Confirmation(string Reason, string Evidence);

internal enum ExecutionKind { Unknown, Mock, SqlServer }

// One recovery pass per exclusive host lease. Immutable request + append-only evidence.
// jobs.state, pending and deleted are a projection updated in the same SQLite transaction.
internal sealed class History
{
    internal const string Job = "IT 퇴사자 처리";
    private readonly string connectionString;
    internal string EnvironmentName { get; }
    internal ExecutionKind Kind { get; }
    private readonly object gate = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };
    internal Action<string>? BeforeSave { get; init; }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string text, params object?[] values)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = text;
        for (int i=0;i<values.Length;i++) command.Parameters.AddWithValue("$p"+i, values[i] ?? DBNull.Value);
        return command;
    }

    private T Use<T>(bool write, Func<SqliteConnection,SqliteTransaction,T> work)
    {
        lock (gate)
        {
            using var db = new SqliteConnection(connectionString);
            db.Open();
            using (var setup = Command(db,null,"PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY;"))
                setup.ExecuteNonQuery();
            using var tx = db.BeginTransaction(deferred: !write);
            var result = work(db,tx);
            tx.Commit();
            return result;
        }
    }

    public History(string path, string environment, ExecutionKind kind)
    {
        if(kind is not (ExecutionKind.Mock or ExecutionKind.SqlServer) || string.IsNullOrWhiteSpace(environment))
            throw new InvalidOperationException("Unknown execution environment");
        Kind=kind;
        EnvironmentName = environment;
        connectionString = new SqliteConnectionStringBuilder { DataSource=path, Pooling=false, DefaultTimeout=1 }.ToString();
        Use(true,(db,tx) =>
        {
            using var integrity = Command(db,tx,"PRAGMA quick_check");
            if ((string?)integrity.ExecuteScalar()!="ok") throw new InvalidDataException();
            using var version = Command(db,tx,"PRAGMA user_version");
            if ((long)version.ExecuteScalar()! == 0)
            {
                using var init = Command(db,tx,"""
                    -- Local history schema excluded
                    """);
                init.ExecuteNonQuery();
            }
            if ((long)version.ExecuteScalar()! != 1) throw new InvalidDataException();
            // Recover only from durable events. A previous release may already have
            // appended Interrupted to an acknowledged commit. Never erase that event.
            using var recover = Command(db,tx,"""
                UPDATE jobs SET state='CommitConfirmed' WHERE pending=1 AND state='Interrupted'
                  AND EXISTS(SELECT 1 FROM events e WHERE e.id=jobs.id AND stage='CommitConfirmed');
                UPDATE jobs SET state='CommitPending' WHERE pending=1 AND state='Interrupted'
                  AND EXISTS(SELECT 1 FROM events e WHERE e.id=jobs.id AND stage='CommitPending');
                INSERT INTO events(id,stamp,stage,detail)
                SELECT id,$p0,CASE state WHEN 'CommitPending' THEN 'CommitUnknown'
                  WHEN 'CommitConfirmed' THEN 'CommittedNeedsReview' ELSE 'Interrupted' END,
                  json_object('Previous',state) FROM jobs
                WHERE pending=1 AND state IN ('Requested','Running','Validated','CommitPending','CommitConfirmed');
                UPDATE jobs SET deleted=COALESCE(deleted,(
                  SELECT json_extract(m.value,'$.Affected') FROM events e,json_each(e.detail,'$.measured') m
                  WHERE e.id=jobs.id AND e.stage='Validated'
                    AND json_extract(m.value,'$.File')='DeleteAttendance.sql' LIMIT 1))
                  WHERE pending=1 AND state='CommitConfirmed';
                UPDATE jobs SET state=CASE state WHEN 'CommitPending' THEN 'CommitUnknown'
                  WHEN 'CommitConfirmed' THEN 'CommittedNeedsReview' ELSE 'Interrupted' END WHERE pending=1
                  AND state IN ('Requested','Running','Validated','CommitPending','CommitConfirmed');
                """,Now());
            return recover.ExecuteNonQuery();
        });
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private void Append(SqliteConnection db, SqliteTransaction tx, Guid id, string stage, object detail)
    {
        BeforeSave?.Invoke(stage);
        using var add = Command(db,tx,"INSERT INTO events(id,stamp,stage,detail) VALUES($p0,$p1,$p2,$p3)",
            id.ToString(),Now(),stage,JsonSerializer.Serialize(detail,Json));
        add.ExecuteNonQuery();
    }

    internal bool HasPending() => Use(false,(db,tx) =>
    {
        using var query = Command(db,tx,"SELECT EXISTS(SELECT 1 FROM jobs WHERE pending=1)");
        return Convert.ToInt64(query.ExecuteScalar()) != 0;
    });

    internal bool Request(Entry request) => Use(true,(db,tx) =>
    {
        var server = request.Scope.Identity;
        using var exists = Command(db,tx,"""
            SELECT count(*) FROM jobs WHERE pending=1 AND server=$p1 COLLATE NOCASE
            AND catalog=$p2 COLLATE NOCASE AND module=$p3 AND ($p5=1 OR (env=$p0 AND emp=$p4))
            """,EnvironmentName,server.Server,server.Database,Plan.Module,request.Target.EmpNo,Kind==ExecutionKind.SqlServer ? 1 : 0);
        var allowed = (long)exists.ExecuteScalar()! == 0;
        var stage = allowed ? "Requested" : "Blocked";
        using var add = Command(db,tx,"INSERT INTO jobs VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,NULL)",
            request.Id.ToString(),request.Requested.ToUniversalTime().ToString("O"),
            request.Requested.LocalDateTime.ToString("yyyy-MM-dd"),EnvironmentName,server.Server,server.Database,
            Plan.Module,Job,request.Target.EmpNo,request.Target.RetireDate,JsonSerializer.Serialize(request,Json),stage,allowed?1:0);
        add.ExecuteNonQuery();
        Append(db,tx,request.Id,stage,new { Confirmed=true, PendingConflict=!allowed });
        return allowed;
    });

    internal void Record(Guid id, string stage, object detail, bool pending=true, long? deleted=null) =>
        Use(true,(db,tx) =>
        {
            using var update = Command(db,tx,"UPDATE jobs SET state=$p0,pending=$p1,deleted=$p2 WHERE id=$p3 AND pending=1",
                stage,pending?1:0,deleted,id.ToString());
            if (update.ExecuteNonQuery()!=1) throw new InvalidDataException();
            Append(db,tx,id,stage,detail);
            return true;
        });

    internal void Finish(Result r)
    {
        bool pending = r.State is Outcome.CommitUnknown or Outcome.RollbackUnknown or Outcome.CommittedReadFailed;
        long? deleted = r.Rollback == Resolution.Confirmed ? 0 :
            r.Commit == Resolution.Confirmed ? r.Measured.Single(x=>x.File=="DeleteAttendance.sql").Affected : null;
        var stage=r.State==Outcome.RolledBack && r.Attempted.Length==0 ? "StoppedBeforeDml" : r.State.ToString();
        Record(r.Id,stage,r,pending,deleted);
    }

    internal void Confirm(Guid id, Guid actor, Confirmation input) => Use(true,(db,tx) =>
    {
        if (actor==Guid.Empty || string.IsNullOrWhiteSpace(input.Reason) || string.IsNullOrWhiteSpace(input.Evidence)
            || input.Reason.Length>200 || input.Evidence.Length>500) throw new OperationError("확인 사유와 근거를 입력하세요.",400);
        using var read = Command(db,tx,"SELECT state FROM jobs WHERE id=$p0 AND pending=1",id.ToString());
        if (read.ExecuteScalar() is not string state || state is not ("Interrupted" or "CommitUnknown" or "RollbackUnknown" or "CommittedReadFailed" or "CommittedNeedsReview"))
            throw new OperationError("수동 확인할 수 없는 상태입니다.");
        Append(db,tx,id,"Manual",new { Actor=actor,Previous=state,input.Reason,input.Evidence });
        using var release = Command(db,tx,"UPDATE jobs SET pending=0 WHERE id=$p0",id.ToString());
        return release.ExecuteNonQuery();
    });

    internal object Detail(Guid id) => Use(true,(db,tx) =>
    {
        using var cmd = Command(db,tx,"SELECT request,state,pending,deleted,env FROM jobs WHERE id=$p0",id.ToString());
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new OperationError("실행 기록이 없습니다.",404);
        var request=JsonSerializer.Deserialize<JsonElement>(row.GetString(0));
        var state=row.GetString(1);
        var pending=row.GetBoolean(2);
        long? deleted=row.IsDBNull(3)?null:row.GetInt64(3);
        var env=row.GetString(4);
        row.Close();
        using var events = Command(db,tx,"SELECT stamp,stage,detail FROM events WHERE id=$p0 ORDER BY seq",id.ToString());
        using var r=events.ExecuteReader();
        List<object> timeline=[];
        while(r.Read()) timeline.Add(new { at=r.GetString(0),stage=r.GetString(1),detail=JsonSerializer.Deserialize<JsonElement>(r.GetString(2)) });
        return new { request,state,pending,deleted,env,timeline };
    });

    internal object List(Filter f) => Use(false,(db,tx) =>
    {
        const string where = """
             FROM jobs WHERE ($p0 IS NULL OR day >= $p0) AND ($p1 IS NULL OR day <= $p1)
             AND ($p2 IS NULL OR emp=$p2) AND ($p3 IS NULL OR job=$p3) AND ($p4 IS NULL OR env=$p4)
             AND ($p5 IS NULL OR state=$p5 OR ($p5='Pending' AND pending=1))
            """;
        object?[] args = [f.From,f.To,f.Employee,f.Job,f.Environment,f.State];
        using var count=Command(db,tx,"SELECT count(*),total(state='Committed'),total(state='RolledBack'),total(state='Blocked'),total(pending) "+where,args);
        using var c=count.ExecuteReader();
        c.Read();
        var totals=Enumerable.Range(0,5).Select(i=>Convert.ToInt64(c.GetValue(i))).ToArray();
        c.Close();
        using var page=Command(db,tx,"SELECT id,stamp,job,emp,retirement,deleted,state,pending "+where+
            " ORDER BY stamp DESC,rowid DESC LIMIT 20 OFFSET $p6",[..args,20L*(Math.Max(1,f.Page)-1)]);
        using var r=page.ExecuteReader();
        List<object> items=[];
        while(r.Read()) items.Add(new { id=r.GetString(0),at=r.GetString(1),job=r.GetString(2),emp=r.GetString(3),
            date=r.GetString(4),deleted=r.IsDBNull(5)?(long?)null:r.GetInt64(5),state=r.GetString(6),pending=r.GetBoolean(7) });
        return new { totals,items };
    });
}
