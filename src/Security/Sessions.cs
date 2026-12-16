using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Mock;
using OperationsLab.Retirement;

namespace OperationsLab.Security;

public sealed class LoginSession
{
    public string Key { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public Guid Owner { get; }
    public Guid Version { get; }
    public DateTimeOffset Expires { get; }
    public MockStore Store { get; } = new();
    public RetirementService Retirement { get; }
    public LabEnvironment Lab { get; }

    public LoginSession(Account account, DateTimeOffset expires, IServiceProvider services)
    {
        Owner = account.Id;
        Version = account.Version;
        Expires = expires;
        Retirement = ActivatorUtilities.CreateInstance<RetirementService>(services, Store);
        Lab = ActivatorUtilities.CreateInstance<LabEnvironment>(services, Retirement);
    }
}

public sealed class Sessions(Accounts users, IServiceProvider services, TimeProvider clock) : BackgroundService
{
    public static TimeSpan Lifetime(bool personal) => TimeSpan.FromHours(personal ? 24 : 8);
    private readonly ConcurrentDictionary<string, LoginSession> active = new();
    // Acquire before any session gate for account mutations, including login.
    public SemaphoreSlim Changes { get; } = new(1, 1);

    public LoginSession Start(Account user)
    {
        var session = new LoginSession(user, clock.GetUtcNow() + Lifetime(users.Local != null), services);
        if (!active.TryAdd(session.Key, session)) throw new InvalidOperationException();
        return session;
    }

    public LoginSession? Find(ClaimsPrincipal? principal)
    {
        var key = principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        return key != null && active.TryGetValue(key, out var session) ? session : null;
    }

    public Account? Current(LoginSession session)
    {
        if (session.Expires <= clock.GetUtcNow() || !active.ContainsKey(session.Key)) return null;
        return users.Read().SingleOrDefault(a => a.Id == session.Owner && a.Enabled && a.Version == session.Version);
    }

    // Removal prevents new work. Wait for an in-flight operation before clearing its state.
    public async Task End(LoginSession session, LoginSession? held = null)
    {
        active.TryRemove(session.Key, out _);
        if (session != held) await session.Lab.Gate.WaitAsync();
        try { session.Lab.Disconnect(); }
        finally { if (session != held) session.Lab.Gate.Release(); }
    }

    public async Task Revoke(Account changed, LoginSession held)
    {
        foreach (var s in active.Values.Where(s => s.Owner == changed.Id && s.Version != changed.Version))
            await End(s, held);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            foreach (var s in active.Values)
                if (s.Expires <= clock.GetUtcNow()) await End(s);
    }
}
