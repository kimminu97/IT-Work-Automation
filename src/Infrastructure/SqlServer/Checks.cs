using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using OperationsLab.Retirement;

namespace OperationsLab.Infrastructure.SqlServer;

public sealed class Checks(string directory)
{
    private static SqlCommand Verified(string path, string expected, int timeout)
    {
        var bytes = File.ReadAllBytes(path);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
            throw new OperationError("연결 또는 스키마 확인 SQL의 해시가 일치하지 않습니다.");
        return new SqlCommand(Encoding.UTF8.GetString(bytes)) { CommandTimeout = timeout };
    }

    public async Task<ServerIdentity> Identify(ISqlSession session, int timeout, CancellationToken ct)
    {
        using var command = Verified(Path.Combine(directory, "Identity.sql"),
            "CC33D7E1891EA4AC1EA94E6EB96D488D325F9E44A8B449149F447A5790591FBA", timeout);
        await using var row = await session.ReadAsync(command, ct);
        if (!await row.ReadAsync(ct) || row.IsDBNull(0) || row.IsDBNull(1) || row.IsDBNull(2))
            throw new OperationError("현재 연결된 서버와 DB를 확인할 수 없습니다.");
        return new(row.GetValue(0).ToString()!, row.GetValue(1).ToString()!, row.GetString(2));
    }

    public async Task<ColumnInfo[]> Schema(ISqlSession session, int timeout, CancellationToken ct)
    {
        using var command = Verified(Path.Combine(directory, "Schema.sql"),
            "331528ED8B3A4023E483001515E2746CE21FC01673225578B8113F8A3C797072", timeout);
        await using var row = await session.ReadAsync(command, ct);
        var list = new List<ColumnInfo>();
        int? Number(int i) => row.IsDBNull(i) ? null : Convert.ToInt32(row.GetValue(i));
        while (await row.ReadAsync(ct))
            list.Add(new(row.GetString(0), row.GetString(1), row.GetString(2),
                         Number(3), Number(4), Number(5), Number(6), row.GetString(7) == "YES"));
        string[] expected = ["Personnel.Field002","Personnel.Field025","Personnel.Field026","Personnel.Field029",
                             "Attendance.Field052","Attendance.Field050","Accounts.Field085","Accounts.Field093","Accounts.Field092"];
        if (list.Count != expected.Length || !expected.ToHashSet().SetEquals(list.Select(c => c.Table + "." + c.Column)))
            throw new OperationError("필수 9개 컬럼을 모두 확인할 수 없습니다. 이름 및 메타데이터 권한을 확인하세요.");
        return list.ToArray();
    }

    public static string? Warning(ColumnInfo[]? schema) =>
        schema?.Any(c => c.Column == "Field050" && c.Type.Contains("time", StringComparison.OrdinalIgnoreCase)) == true
            ? "Field050에 시간이 포함됩니다. 기존 > 조건에서 퇴사일 자정 이후의 당일 기록도 대상이 될 수 있습니다." : null;
}
