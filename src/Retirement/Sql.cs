namespace OperationsLab.Retirement;

// Fixed templates for review only. No SQL executor is registered in Phase 1.
public static class Sql
{
    public const string ReadHr = """
        SELECT Field025, Field026, Field029, *
        FROM LocalDatabase.dbo.Personnel
        WHERE Field002 = @EmpNo;
        """;

    public const string ReadAttendance = """
        SELECT *
        FROM LocalDatabase.dbo.Attendance
        WHERE Field052 = @EmpNo
          AND Field050 > @RetireDate
        ORDER BY Field050 DESC;
        """;

    public const string ReadAccount = """
        SELECT Field093, Field092, *
        FROM LocalDatabase.dbo.Accounts
        WHERE Field085 = @UserId;
        """;

    public const string Changes = """
        -- 1. 인사정보 변경
        UPDATE LocalDatabase.dbo.Personnel
        SET Field025 = '71',
            Field026 = @RetireDate,
            Field029 = ''
        WHERE Field002 = @EmpNo;

        -- 2. 근태기록 삭제
        DELETE FROM LocalDatabase.dbo.Attendance
        WHERE Field052 = @EmpNo
          AND Field050 > @RetireDate;

        -- 3. IT 계정 비활성화
        UPDATE LocalDatabase.dbo.Accounts
        SET Field093 = '',
            Field092 = 'N'
        WHERE Field085 = @UserId;
        """;
}
