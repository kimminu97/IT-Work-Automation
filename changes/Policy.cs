using OperationsLab.Retirement;

namespace OperationsLab.Changes;

internal enum Reason
{
    MissingPerson, MultiplePeople, MissingAccount, MultipleAccounts, DuplicateDay, DateMismatch,
    Completed, TargetMismatch, RemainingDays, Confirmation, InvalidSession, Expired, Stale,
    SqlChanged, Identity, Schema, Query, AffectedRows, Goal, Cancelled, Deadlock, Timeout,
    CommitUnknown, RollbackUnknown, FinalRead, LockTimeout, HistoryFailure, Pending, WaitCancelled, WaitTimeout
}
internal sealed record Issue(Reason Code, string Message);
internal sealed record Duplicate(string Date, int Count, DayKey[] Keys);
internal sealed record Decision(Issue[] Blocks, Issue? Warning, string? RegisteredDate,
    string RequestedDate, Duplicate[] Duplicates)
{
    internal bool Allowed => Blocks.Length == 0;
}

internal static class Policy
{
    private static bool Blank(string? code) => code != null && code.All(c => c == ' ');

    internal static Decision Evaluate(Target target, Rows rows)
    {
        List<Issue> blocks = [];
        var people = rows.People;
        var accounts = rows.Accounts;
        if (people.Length == 0) blocks.Add(new(Reason.MissingPerson, "인사정보가 없습니다."));
        if (people.Length > 1) blocks.Add(new(Reason.MultiplePeople, "인사정보가 여러 건입니다."));
        if (accounts.Length == 0) blocks.Add(new(Reason.MissingAccount,
            "IT 계정이 존재하지 않습니다. 인사정보 변경 및 근태기록 삭제를 포함한 전체 퇴사 처리를 실행할 수 없습니다."));
        if (accounts.Length > 1) blocks.Add(new(Reason.MultipleAccounts, "IT 계정이 여러 건입니다."));
        var duplicates = rows.Days.GroupBy(d => (d.Key.Field052, d.Key.Field050))
            .Where(g => g.Count() > 1).Select(g => new Duplicate(g.Key.Field050, g.Count(),
                g.Select(d => d.Key).ToArray())).ToArray();
        if (duplicates.Length > 0) blocks.Add(new(Reason.DuplicateDay,
            "동일 사원의 동일 날짜에 여러 건의 근태기록이 존재합니다. 데이터 이상 여부를 직접 확인해야 하므로 퇴사 처리를 실행할 수 없습니다."));

        var date = target.SqlDate();
        if (people.Any(p => p.Field002 != target.EmpNo) || accounts.Any(a => a.Field085 != target.UserId()) ||
            rows.Days.Any(d => d.Key.Field052 != target.EmpNo || string.CompareOrdinal(d.Key.Field050, date) <= 0))
            blocks.Add(new(Reason.TargetMismatch, "조회 대상과 바인딩 값이 다릅니다."));
        var hr = people.Length == 1 ? people[0] : null;
        if (hr?.Field025 == "71" && hr.Field026 != date)
            blocks.Add(new(Reason.DateMismatch,
                "이미 퇴사 처리된 직원이며 등록된 퇴사일과 입력한 퇴사일이 일치하지 않습니다. 기존 퇴사일을 확인해 주세요."));
        if (Goal(target, rows, rows)) blocks.Add(new(Reason.Completed, "이미 처리 완료 상태입니다."));
        Issue? warning = blocks.Count == 0 && hr?.Field025 == "71" && rows.Days.Length != 0
            ? new(Reason.RemainingDays, "이미 퇴사 처리된 직원이지만 퇴사일 이후 근태기록이 존재합니다. 기존 퇴사 처리 SQL을 그대로 실행하시겠습니까?")
            : null;
        return new(blocks.ToArray(), warning, hr?.Field026, date, duplicates);
    }

    internal static bool Goal(Target target, Rows approved, Rows current) =>
        approved.People is [var original] && approved.Accounts is [var account] &&
        current.People is [var hr] && current.Accounts is [var user] && current.Days.Length == 0 &&
        hr.Field001 == original.Field001 && hr.Field002 == original.Field002 && hr.Field002 == target.EmpNo &&
        hr.Field025 == "71" && hr.Field026 == target.SqlDate() && Blank(hr.Field029) &&
        user.Field085 == account.Field085 && user.Field085 == target.UserId() &&
        user.Field092 == "N" && Blank(user.Field093);
}
