using System.Globalization;

namespace OperationsLab.Retirement;

public sealed class RetirementService(IRetirementStore store, TimeProvider clock)
{
    private sealed record Ticket(Review Review, DateTimeOffset Expires);
    private readonly Dictionary<Guid, Ticket> tickets = [];
    private readonly object gate = new();

    public Review Preview(Target target)
    {
        target.Validate();
        lock (gate)
        {
            var current = store.Transaction(db => Inspect(db, target));
            if (current.Status != "ready") return current;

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

    public Receipt Execute(Execution request)
    {
        if (request.Target is null || !request.Confirmed)
            throw new OperationError("대상자와 변경 내역을 확인하세요.", 400);
        request.Target.Validate();
        lock (gate)
        {
            if (!tickets.Remove(request.Token, out var ticket) || ticket.Expires <= clock.GetUtcNow()
                || ticket.Review.Target != request.Target)
                throw new OperationError("조회 결과가 유효하지 않습니다. 다시 조회하세요.");

            var target = request.Target;
            var actual = store.Transaction(db =>
            {
                var before = Inspect(db, target);
                if (before.Status != "ready" || !before.Data.Matches(ticket.Review.Data))
                    throw new OperationError("조회 후 대상 데이터가 변경되었습니다. 다시 조회하세요.");

                var changed = new Counts(db.UpdateHr(target), db.DeleteAttendance(target), db.DisableAccount(target));
                var after = Inspect(db, target);
                if (changed != ticket.Review.Planned || !Verified(after))
                    throw new OperationError("변경 건수 또는 검증 결과가 일치하지 않아 전체 롤백했습니다.");
                return changed;
            });

            // Verify the committed state independently of the pre-commit check.
            var current = store.Transaction(db => Inspect(db, target));
            if (!Verified(current))
                throw new OperationError("처리 후 재조회 결과가 일치하지 않습니다. 현재 상태를 확인하세요.");
            return new(actual, current);
        }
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
        review.Status == "completed" && review.Data.People[0].Field026 == review.Target.SqlDate
        && review.Data.Days.Length == 0;

    private static Review Inspect(IRetirementSession db, Target target)
    {
        var data = db.Read(target);
        Review Blocked(string message, string status = "review") =>
            new(target, data, status, message, new(0, 0, 0), null, Sql.Changes);

        if (data.People.Length == 0) return Blocked("사원번호에 해당하는 인사정보가 없습니다.", "missing");
        if (data.People.Length != 1) return Blocked($"인사정보가 {data.People.Length}건 조회되었습니다. 중복 데이터를 확인하세요.");
        if (data.Accounts.Length == 0) return Blocked("IT 계정이 존재하지 않습니다.");
        if (data.Accounts.Length != 1) return Blocked($"IT 계정이 {data.Accounts.Length}건 조회되었습니다. 중복 데이터를 확인하세요.");

        var hr = data.People[0];
        var account = data.Accounts[0];
        if (hr.Field025 == "71" && hr.Field029 == "" && account is { Field093: "", Field092: "N" }
            && DateOnly.TryParseExact(hr.Field026, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var saved))
        {
            // A different requested date must never hide leftover attendance after the saved date.
            var recorded = target with { RetireDate = saved.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            var savedData = target == recorded ? data : db.Read(recorded);
            if (savedData.Days.Length == 0)
                return Blocked($"이미 퇴사 처리된 사원입니다. 등록된 퇴사일은 {recorded.RetireDate}입니다.", "completed");
        }

        if (hr.Field025 != "01" || hr.Field026 != "" || string.IsNullOrWhiteSpace(hr.Field029)
            || account.Field092 != "Y" || string.IsNullOrWhiteSpace(account.Field093))
            return Blocked("일부만 처리되었거나 상태가 불명확합니다. 인사·근태 및 계정정보를 확인하세요.");

        return new(target, data, "ready", "", new(1, data.Days.Length, 1), null, Sql.Changes);
    }
}
