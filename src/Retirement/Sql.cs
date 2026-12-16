using System.Security.Cryptography;
using System.Text;

namespace OperationsLab.Retirement;

public sealed record Bindings(string EmpNo, string RetireDate, string UserId);
public sealed record SqlStep(string File, string Table, string[] Parameters, string Text, string Hash);
public sealed record SqlPlan(string Environment, string Database, string Version, Bindings Bindings,
                             SqlStep[] Reads, SqlStep[] Writes);

public sealed class SqlCatalog(string directory)
{
    public const string Database = "LocalDatabase";
    private const string ReadOnlyApproved = "B4D139716AB4A4F884146C80F405903F3CD755096055E767EFAA06DDCE9541C7";
    private const string Approved = "6E7178A1A31987A515D905927705EEA396BA306F5DE0E8CB2A3210DFF992E007";

    // Approval covers order, role, filename, table, binding names and every byte.
    public SqlPlan Load(Target target) => Load(target, false);
    public SqlPlan LoadReadOnly(Target target) => Load(target, true);

    private SqlPlan Load(Target target, bool readOnly)
    {
        var environment = readOnly ? "MSSQL" : "Mock";
        var role = readOnly ? "Preview" : "Write";
        var manifest = new StringBuilder($"{environment}|{Database}\n");

        SqlStep LoadStep(string role, string file, string table, params string[] names)
        {
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(directory, file));
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                manifest.Append($"{role}|{file}|{table}|{string.Join(',', names)}|{hash}\n");
                return new(file, table, names, new UTF8Encoding(false, true).GetString(bytes), hash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                throw new OperationError($"필수 SQL 파일을 읽을 수 없습니다. {file} 파일을 확인하세요.", 503);
            }
        }

        SqlStep[] reads = [
            LoadStep("Read", "SelectEmployee.sql", "dbo.Personnel", "@EmpNo"),
            LoadStep("Read", "SelectAttendance.sql", "dbo.Attendance", "@EmpNo", "@RetireDate"),
            LoadStep("Read", "SelectAccount.sql", "dbo.Accounts", "@UserId")
        ];
        SqlStep[] writes = [
            LoadStep(role, "UpdateEmployee.sql", "dbo.Personnel", "@EmpNo", "@RetireDate"),
            LoadStep(role, "DeleteAttendance.sql", "dbo.Attendance", "@EmpNo", "@RetireDate"),
            LoadStep(role, "UpdateAccount.sql", "dbo.Accounts", "@UserId")
        ];
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString())));
        if (version != (readOnly ? ReadOnlyApproved : Approved))
            throw new OperationError("승인되지 않은 SQL 내용 또는 구성입니다. 파일을 검토하세요.", 503);
        return new(environment, Database, version,
                   new(target.EmpNo, target.SqlDate(), target.UserId()), reads, writes);
    }
}
