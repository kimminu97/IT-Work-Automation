using OperationsLab.Retirement;

namespace OperationsLab.Infrastructure.SqlServer;

public sealed record SqlServerSettings(string Mode = "Mock", string Server = "", int? Port = null,
    string Instance = "", string Auth = "Windows",
    string Login = "", int ConnectTimeout = 10, int CommandTimeout = 30,
    string Encryption = "Mandatory", bool TrustServerCertificate = false)
{
    public void Validate(string? password)
    {
        if (Encryption is not ("Optional" or "Mandatory"))
            throw new OperationError("암호화 설정은 Optional 또는 Mandatory만 허용합니다.", 400);
        if (Mode == "Mock") return;
        if (Mode != "MSSQL" || string.IsNullOrWhiteSpace(Server)
            || Server.IndexOfAny([';', ',', '\\', '/', '=']) >= 0 || Instance is null
            || Instance.IndexOfAny([';', ',', '\\', '/', '=']) >= 0 || Port is < 1 or > 65535
            || Port != null && Instance.Length != 0 || Auth is not ("Windows" or "Sql")
            || ConnectTimeout is < 1 or > 300 || CommandTimeout is < 1 or > 3600)
            throw new OperationError("서버, 포트 또는 인스턴스, 인증과 제한 시간을 확인하세요.", 400);
        if (Auth == "Sql" && (string.IsNullOrWhiteSpace(Login) || string.IsNullOrEmpty(password)))
            throw new OperationError("SQL Server 로그인 ID와 비밀번호를 입력하세요.", 400);
    }
}

// This request type is never returned. Keep the password out of record formatting.
public sealed class SaveSettings
{
    public required SqlServerSettings Settings { get; init; }
    public string? Password { get; init; }
}

public sealed record ServerIdentity(string Server, string Version, string Database);
public sealed record ConnectionTest(ServerIdentity Identity, long Ms);
public sealed record ColumnInfo(string Table, string Column, string Type, int? Length, int? Precision,
    int? Scale, int? TimePrecision, bool Nullable);

public static class SqlErrors
{
    public static string Explain(Exception error)
    {
        if (error is OperationError op) return op.Message;
        if (error is Microsoft.Data.SqlClient.SqlException sql)
        {
            if (sql.Number == 18456) return "인증에 실패했습니다. 인증 방식과 로그인 정보를 확인하세요.";
            if (sql.Number == -2) return "제한 시간을 초과했습니다. 서버 상태와 설정을 확인하세요.";
            if (sql.Number == 229) return "조회 권한이 없습니다. DB 관리자에게 문의하세요.";
        }
        for (var ex = error; ex != null; ex = ex.InnerException)
            if (ex is System.Security.Authentication.AuthenticationException ||
                ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("인증서"))
                return "인증서 검증에 실패했습니다. 서버 이름과 인증서의 이름, 만료일 및 신뢰할 수 있는 발급 체인을 확인하세요.";
        return "SQL Server 연결 또는 조회에 실패했습니다. 서버 주소, DB, 인증 및 조회 권한을 확인하세요.";
    }
}
