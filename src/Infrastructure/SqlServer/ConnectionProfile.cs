using System.Security.Cryptography;
using System.Text.Json;
using OperationsLab.Retirement;

namespace OperationsLab.Infrastructure.SqlServer;

public sealed class ConnectRequest
{
    public SaveSettings? Input { get; init; }
    public bool Saved { get; init; }
    public bool Remember { get; init; }
}

public sealed class ConnectionProfile(string directory)
{
    private readonly string path = Path.Combine(directory, "connection.dat");
    public bool Exists => File.Exists(path);

    public SaveSettings Load()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        try
        {
            var data = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var value = JsonSerializer.Deserialize<SaveSettings>(data);
                if (value?.Settings?.Mode != "MSSQL") throw new InvalidDataException();
                value.Settings.Validate(value.Password);
                return value;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch
        {
            throw new OperationError("저장된 정보를 읽을 수 없습니다. 같은 Windows 사용자와 PC인지 확인하거나 접속 정보를 다시 입력하세요.");
        }
    }

    public void Save(SaveSettings value)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(value);
            try
            {
                var encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
                using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(encrypted);
                stream.Flush(true);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
            File.Move(temp, path, true);
        }
        catch { throw new OperationError("DB 검증은 완료했지만 Windows 암호화 저장에 실패했습니다. 저장 위치와 권한을 확인하세요."); }
        finally { File.Delete(temp); }
    }

    public void Delete()
    {
        try { File.Delete(path); }
        catch { throw new OperationError("연결을 해제했지만 프로필을 삭제하지 못했습니다. 파일 권한을 확인하세요."); }
    }
}
