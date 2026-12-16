using System.Security.Cryptography;

namespace OperationsLab.Security;

public sealed class LocalLaunch(TimeProvider clock, string? address=null)
{
    public string Address => address ?? Origin;
    public const string Origin = "http://localhost:5186";
    private readonly object gate = new();
    private byte[]? digest;
    private long issued;

    public void Open(Action<string> launch)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        lock (gate)
        {
            digest = SHA256.HashData(key);
            issued = clock.GetTimestamp();
        }
        try { launch(Address + "/local.html#" + Convert.ToHexString(key)); }
        catch
        {
            lock (gate) digest = null;
            Console.Error.WriteLine("브라우저를 열지 못했습니다. 기본 브라우저를 확인한 뒤 Ctrl+C로 종료하고 다시 실행하세요.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public bool Consume(string? key)
    {
        Span<byte> bytes = stackalloc byte[32];
        if (key?.Length != 64 || Convert.FromHexString(key, bytes, out _, out _) != System.Buffers.OperationStatus.Done)
            return false;
        lock (gate)
        {
            if (digest == null) return false;
            if (clock.GetElapsedTime(issued) >= TimeSpan.FromSeconds(60))
            {
                digest = null;
                return false;
            }
            if (!CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(bytes))) return false;
            digest = null;
            return true;
        }
    }
}
