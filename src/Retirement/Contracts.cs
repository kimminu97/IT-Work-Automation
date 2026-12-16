using System.Globalization;
using System.Text.RegularExpressions;

namespace OperationsLab.Retirement;

public sealed record Target(string EmpNo, string RetireDate)
{
    public string UserId() => "M" + EmpNo;
    public string SqlDate() => RetireDate.Replace("-", "");

    public void Validate(bool mock = true)
    {
        if (string.IsNullOrWhiteSpace(EmpNo)) throw new OperationError("사원번호를 입력하세요.", 400);
        if (mock && !Regex.IsMatch(EmpNo, @"\A[0-9]{1,32}\z"))
            throw new OperationError("사원번호는 숫자 1~32자리로 입력하세요.", 400);
        if (!DateOnly.TryParseExact(RetireDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                    DateTimeStyles.None, out _))
            throw new OperationError("올바른 퇴사일을 입력하세요.", 400);
    }
}

public sealed record Hr(string Field002, string? Field025, string? Field026, string? Field029);
public sealed record Attendance(string Field052, string Field050);
public sealed record Account(string Field085, string? Field093, string? Field092);
public sealed record DisplayInfo(string Name, string Store);
public sealed record Snapshot(Hr[] People, Attendance[] Days, Account[] Accounts, DisplayInfo? Info)
{
    public bool Matches(Snapshot other) =>
        People.SequenceEqual(other.People) && Days.SequenceEqual(other.Days)
        && Accounts.SequenceEqual(other.Accounts) && Info == other.Info;
}

public sealed record Counts(int Hr, int Days, int Account);
public sealed record QueryRun(string File, string[] Parameters, int? Rows, long Ms, bool Success);
public sealed record QueryTrace(string Server, string Database, QueryRun[] Runs, string? Warning);
public sealed record Review(Target Target, Snapshot Data, string Status, string Message,
                            Counts Planned, Guid? Token, SqlPlan Sql, QueryTrace? Trace = null)
{
    // Display only. Keep the optional MSSQL name outside the snapshot used for approval.
    public string? EmployeeName { get; init; }
    public bool CanSimulate => Sql.Environment == "Mock" && Data.People.Length == 1
        && Data.Accounts.Length == 1 && Status is "ready" or "partial";
}
public sealed record Approval(Target Target, Guid Token, string Version, bool Confirmed);
public sealed record Permit(Guid Token);
public sealed record Execution(Target Target, Guid Token, bool Confirmed);
public sealed record Receipt(Counts Actual, Review Current);
public sealed class OperationError(string message, int code = 409) : Exception(message)
{
    public int Code => code;
}

// Read and all writes within a callback share one consistent transaction.
// The adapter commits only on normal return and rolls back on any exception.
public interface IRetirementStore
{
    T Transaction<T>(Func<IRetirementSession, T> work);
}

public interface IRetirementSession
{
    Snapshot Read(Target target);
    int UpdateHr(Target target);
    int DeleteAttendance(Target target);
    int DisableAccount(Target target);
    bool MatchesChanges(Target target, Snapshot approved);
}
