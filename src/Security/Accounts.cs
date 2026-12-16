using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using OperationsLab.Retirement;

namespace OperationsLab.Security;

public sealed record Account(Guid Id, string Login, string Display, string Hash, bool Enabled, bool Manager,
    DateTimeOffset Created, DateTimeOffset Updated, Guid Version)
{
    public object Summary() => new { Id, Login, Display, Enabled, Manager };
}

public sealed class Accounts : IDisposable
{
    private readonly FileStream lease;
    private readonly string file;
    private readonly string marker;
    private readonly object gate = new();
    private readonly PasswordHasher<Account> hasher = new();
    private readonly string dummy;

    public Account? Local { get; }

    public Accounts(string directory, bool personal = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var folder = new DirectoryInfo(directory);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        foreach (var sid in new[] { identity.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        if (!folder.Exists) folder.Create(acl);
        folder.Refresh();
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        folder.SetAccessControl(acl);
        lease = new(Path.Combine(directory, "users.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        file = Path.Combine(directory, "users.json");
        marker = file + ".initialized";
        if (personal)
        {
            // Stable per-Windows-user audit identifier. Never persisted as a login account.
            var sid = System.Text.Encoding.UTF8.GetBytes(identity.User!.Value);
            var owner = new Guid(SHA256.HashData(sid).AsSpan(0, 16));
            var now = DateTimeOffset.UtcNow;
            Local = new(owner, "Local", "Local", "", true, false, now, now, Guid.NewGuid());
        }
        dummy = hasher.HashPassword(null!, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    }

    public void Dispose() => lease.Dispose();

    private static bool ValidId(string? login) => login is { Length: <= 40 } &&
        Regex.IsMatch(login, @"\A[a-zA-Z0-9._-]+\z");
    private static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name)
        && name.Length <= 48 && !name.Any(char.IsControl);

    public Account[] Read()
    {
        lock (gate)
        {
            if (Local != null) return [Local];
            if (!File.Exists(marker)) throw new InvalidDataException();
            var rows = JsonSerializer.Deserialize<Account[]>(File.ReadAllBytes(file))
                ?? throw new InvalidDataException();
            if (!rows.Any(a => a.Manager && a.Enabled) || rows.Any(a => !ValidId(a.Login)
                || !ValidName(a.Display) || a.Id == Guid.Empty || a.Version == Guid.Empty
                || a.Created == default || a.Updated < a.Created || string.IsNullOrEmpty(a.Hash)
                || Convert.FromBase64String(a.Hash) is not [1, ..] || a.Hash.Length != dummy.Length)
                || rows.DistinctBy(a => a.Id).Count() != rows.Length
                || rows.DistinctBy(a => a.Login, StringComparer.OrdinalIgnoreCase).Count() != rows.Length)
                throw new InvalidDataException();
            return rows;
        }
    }

    private void Save(Account[] rows)
    {
        if (Local != null) throw new InvalidOperationException();
        var temp = file + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, rows);
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    private Account SetPassword(Account user, string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length is < 12 or > 128)
            throw new OperationError("프로그램 비밀번호를 12~128자로 입력하세요.", 400);
        return user with { Hash = hasher.HashPassword(user, password), Version = Guid.NewGuid() };
    }

    public Account? Verify(string login, string password)
    {
        if (Local != null) return null;
        var user = Read().SingleOrDefault(a => string.Equals(a.Login, login, StringComparison.OrdinalIgnoreCase));
        var valid = hasher.VerifyHashedPassword(user!, user?.Hash ?? dummy, password ?? "")
            != PasswordVerificationResult.Failed;
        return valid && user is { Enabled: true } ? user : null;
    }

    public Account Create(string login, string display, string password, bool manager, bool initial = false)
    {
        lock (gate)
        {
            if (initial && (!manager || File.Exists(file) || File.Exists(marker))) throw new InvalidOperationException();
            Account[] rows = initial ? [] : Read();
            if (!ValidName(display) || !ValidId(login) ||
                rows.Any(a => a.Login.Equals(login, StringComparison.OrdinalIgnoreCase)))
                throw new OperationError("ID 중복 또는 ID·표시 이름 형식을 확인하세요.", 400);
            var now = DateTimeOffset.UtcNow;
            var user = SetPassword(new(Guid.NewGuid(), login, display, "", true, manager, now, now, default), password);
            if (initial) File.Open(marker, FileMode.CreateNew).Dispose();
            Save([..rows, user]);
            return user;
        }
    }

    public Account Update(Guid id, string? display = null, bool? enabled = null, bool? manager = null,
        string? password = null)
    {
        lock (gate)
        {
            var rows = Read();
            int i = Array.FindIndex(rows, x => x.Id == id);
            if (i < 0) throw new OperationError("계정을 찾을 수 없습니다.", 404);
            var old = rows[i];
            var user = old with { Display = display ?? old.Display, Enabled = enabled ?? old.Enabled,
                Manager = manager ?? old.Manager, Updated = DateTimeOffset.UtcNow };
            if (!ValidName(user.Display)) throw new OperationError("표시 이름을 확인하세요.", 400);
            if (old.Enabled != user.Enabled || old.Manager != user.Manager)
                user = user with { Version = Guid.NewGuid() };
            rows[i] = password == null ? user : SetPassword(user, password);
            if (!rows.Any(a => a.Enabled && a.Manager))
                throw new OperationError("활성 계정 관리 담당자가 한 명 이상 필요합니다.");
            Save(rows);
            return rows[i];
        }
    }

    public void Initialize()
    {
        if (Console.IsInputRedirected || File.Exists(file) || File.Exists(marker))
            throw new InvalidOperationException();
        Console.Write("관리자 ID (영문, 숫자, . _ - / 최대 40자) > ");
        var login = Console.ReadLine();
        Console.Write("표시 이름 > ");
        var name = Console.ReadLine();
        string Masked()
        {
            Console.Write("프로그램 비밀번호 (12~128자) > ");
            var value = new System.Text.StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(true);
                if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return value.ToString(); }
                if (key.Key == ConsoleKey.Backspace && value.Length > 0)
                { value.Length--; Console.Write("\b \b"); }
                else if (!char.IsControl(key.KeyChar)) { value.Append(key.KeyChar); Console.Write('*'); }
            }
        }
        var password = Masked();
        if (password != Masked()) throw new OperationError("비밀번호가 일치하지 않습니다.");
        Create(login!, name!, password, true, true);
    }
}
