namespace OperationsLab.Retirement;

public sealed class RetirementService(IRetirementStore store, TimeProvider clock, SqlCatalog sql)
{
    private sealed record Ticket(Review Review, DateTimeOffset Expires, bool Approved = false);
    private readonly Dictionary<Guid, Ticket> tickets = [];
    private readonly object gate = new();

    public Review Preview(Target target)
    {
        target.Validate();
        lock (gate)
        {
            var plan = sql.Load(target);
            var current = store.Transaction(db => Inspect(db, target, plan));
            if (!current.CanSimulate) return current;

            var now = clock.GetUtcNow();
            foreach (var id in tickets.Where(t => t.Value.Expires <= now).Select(t => t.Key).ToArray())
                tickets.Remove(id);
            if (tickets.Count >= 256)
                tickets.Remove(tickets.MinBy(t => t.Value.Expires).Key);

            var token = Guid.NewGuid();
            current = current with { Token = token };
            tickets.Add(token, new(current, now.AddMinutes(15)));
            return current;
        }
    }

    private Ticket Take(Guid token, Target target, bool approved)
    {
        if (!tickets.Remove(token, out var ticket) || ticket.Expires <= clock.GetUtcNow()
            || ticket.Review.Target != target || ticket.Approved != approved)
            throw new OperationError("조회 또는 실행 승인이 유효하지 않습니다. 다시 조회하세요.");
        return ticket;
    }

    private Review Recheck(IRetirementSession db, Review reviewed)
    {
        var plan = sql.Load(reviewed.Target);
        if (plan.Version != reviewed.Sql.Version || plan.Bindings != reviewed.Sql.Bindings)
            throw new OperationError("SQL 또는 파라미터가 변경되었습니다. 다시 조회하세요.");
        var now = Inspect(db, reviewed.Target, plan);
        if (!now.CanSimulate || now.Planned != reviewed.Planned || !now.Data.Matches(reviewed.Data))
            throw new OperationError("조회 후 대상 데이터가 변경되었습니다. 다시 조회하세요.");
        return now;
    }

    public Permit Approve(Approval request)
    {
        if (request.Target is null || !request.Confirmed)
            throw new OperationError("대상자와 변경 내역을 확인하세요.", 400);
        request.Target.Validate();
        lock (gate)
        {
            var ticket = Take(request.Token, request.Target, false);
            if (ticket.Review.Sql.Version != request.Version)
                throw new OperationError("검토한 SQL 버전이 다릅니다. 다시 조회하세요.");
            store.Transaction(db => Recheck(db, ticket.Review));
            var permit = new Permit(Guid.NewGuid());
            tickets.Add(permit.Token, ticket with { Approved = true });
            return permit;
        }
    }

    public Receipt Execute(Execution request)
    {
        if (request.Target is null || !request.Confirmed)
            throw new OperationError("대상자와 변경 내역을 확인하세요.", 400);
        request.Target.Validate();
        lock (gate)
        {
            var ticket = Take(request.Token, request.Target, true);
            var target = request.Target;
            var actual = store.Transaction(db =>
            {
                var before = Recheck(db, ticket.Review);
                var changed = new Counts(db.UpdateHr(target), db.DeleteAttendance(target), db.DisableAccount(target));
                var after = Inspect(db, target, before.Sql);
                if (changed != ticket.Review.Planned || !db.MatchesChanges(target, ticket.Review.Data) || !Verified(after))
                    throw new OperationError("변경 대상, 건수 또는 검증 결과가 일치하지 않아 전체 롤백했습니다.");
                return changed;
            });

            // Verify the committed state independently of the pre-commit check.
            var current = store.Transaction(db => Inspect(db, target, ticket.Review.Sql));
            if (!Verified(current))
                throw new OperationError("처리 후 재조회 결과가 일치하지 않습니다. 현재 상태를 확인하세요.");
            return new(actual, current);
        }
    }

    public void Invalidate()
    {
        lock (gate) tickets.Clear();
    }

    public void ResetMock(Action reset)
    {
        lock (gate)
        {
            reset();
            tickets.Clear();
        }
    }

    private static bool Verified(Review review) =>
        review.Status == "completed" && review.Data.People.Single() == new Hr(review.Target.EmpNo,"71",review.Target.SqlDate(),"")
        && review.Data.Accounts.Single() == new Account(review.Target.UserId(),"","N")
        && review.Data.Days.Length == 0;

    private static Review Inspect(IRetirementSession db, Target target, SqlPlan sql)
    {
        var data = db.Read(target);
        var review = Describe(target, data, sql);
        if (!review.CanSimulate) return review;
        var hr = data.People.Single();
        var account = data.Accounts.Single();
        if (hr.Field002 != target.EmpNo || account.Field085 != target.UserId() ||
            data.Days.Any(day => day.Field052 != target.EmpNo || string.CompareOrdinal(day.Field050, target.SqlDate()) <= 0))
            return review with { Status = "review", Message = "조회된 대상이 입력한 사원번호 또는 날짜 조건과 다릅니다." };
        return review;
    }

    // Describes SELECT results only. No filtering by personnel or account code.
    public static Review Describe(Target target, Snapshot data, SqlPlan sql)
    {
        var counts = new Counts(data.People.Length, data.Days.Length, data.Accounts.Length);
        Review Result(string status, string message) => new(target, data, status, message, counts, null, sql);
        var warnings = new List<string>();
        if (counts.Hr == 0) warnings.Add("인사정보가 없습니다.");
        if (counts.Hr > 1) warnings.Add($"인사정보가 {counts.Hr}건 조회되었습니다.");
        if (counts.Account == 0) warnings.Add("IT 계정이 존재하지 않습니다.");
        if (counts.Account > 1) warnings.Add($"IT 계정이 {counts.Account}건 조회되었습니다.");
        if (warnings.Count > 0) return Result(counts.Hr == 0 ? "missing" : "review", string.Join(" ", warnings));
        var hr = data.People[0];
        var account = data.Accounts[0];
        // SQL Server can pad an empty CHAR department with spaces. Keep raw values for rechecks.
        bool EmptyDepartment(string? value) => value == "" ||
            (sql.Environment == "MSSQL" && value != null && value.All(c => c == ' '));
        bool[] matches = [hr.Field025 == "71", hr.Field026 == target.SqlDate(), EmptyDepartment(hr.Field029),
                          EmptyDepartment(account.Field093), account.Field092 == "N"];
        if (matches.All(m => m) && counts.Days == 0)
            return Result("completed", "이미 퇴사 처리된 상태와 일치합니다. 삭제 대상이 없습니다.");
        if (matches.Any(m => m))
            return Result("partial", "일부 항목이 이미 목표 값입니다. 입력한 퇴사일과 근태기록을 확인하세요.");
        return Result("ready", "");
    }
}
