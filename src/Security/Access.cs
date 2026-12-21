using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using OperationsLab.Retirement;

namespace OperationsLab.Security;

public static class Access
{
    // Only isolated endpoints opt in. Execute reacquires the session gate after queueing.
    public sealed class DeferredExecution;
    public sealed class ExecutionProgress;
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public static void AddAccess(this IServiceCollection services, bool personal, bool isolated=false, bool sqlLab=false)
    {
        services.AddSingleton<Sessions>();
        services.AddHostedService(sp => sp.GetRequiredService<Sessions>());
        services.AddHttpContextAccessor();
        services.AddScoped(sp => (LoginSession)sp.GetRequiredService<IHttpContextAccessor>()
            .HttpContext!.Items[typeof(LoginSession)]!);
        services.AddScoped(sp => sp.GetRequiredService<LoginSession>().Lab);
        services.AddScoped(sp => sp.GetRequiredService<LoginSession>().Retirement);
        services.AddScoped(sp => sp.GetRequiredService<LoginSession>().Store);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAuthentication(Scheme).AddCookie(options =>
        {
            options.Cookie.Name = sqlLab ? "SqlLab.Login" : isolated ? "Phase4.Login" : "Lab.Login";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = Sessions.Lifetime(personal);
            options.SlidingExpiration = false;
            options.Events.OnValidatePrincipal = context =>
            {
                var sessions = context.HttpContext.RequestServices.GetRequiredService<Sessions>();
                var session = sessions.Find(context.Principal);
                if (session == null || sessions.Current(session) == null) context.RejectPrincipal();
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToLogin = context =>
            {
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    context.HttpContext.RequestServices.GetRequiredService<Audit>().Write(null, "unauthenticated", false);
                    context.Response.StatusCode = 401;
                }
                else context.Response.Redirect(personal ? "/local.html" : "/login.html");
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                var sessions = context.HttpContext.RequestServices.GetRequiredService<Sessions>();
                context.HttpContext.RequestServices.GetRequiredService<Audit>()
                    .Write(sessions.Find(context.HttpContext.User)?.Owner, "forbidden", false);
                context.Response.StatusCode = 403;
                return Task.CompletedTask;
            };
        });
        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
            options.AddPolicy("accounts", policy => policy.RequireAuthenticatedUser().RequireClaim("manager", "yes"));
        });
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF";
            options.Cookie.Name = sqlLab ? "SqlLab.Csrf" : isolated ? "Phase4.Csrf" : "Lab.Csrf";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
        services.AddRateLimiter(options =>
        {
            options.AddFixedWindowLimiter("login", limit =>
            {
                limit.PermitLimit = 12;
                limit.Window = TimeSpan.FromMinutes(1);
                limit.QueueLimit = 0;
            });
            options.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.StatusCode = 429;
                context.HttpContext.RequestServices.GetRequiredService<Audit>().Write(null, "login-limit", false);
                return ValueTask.CompletedTask;
            };
        });
    }

    public static async Task Protect(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && (!request.HasJsonContentType() ||
                !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context)))
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (!request.Path.StartsWithSegments("/api")) { await next(context); return; }
        var sessions = context.RequestServices.GetRequiredService<Sessions>();
        var mutation = HttpMethods.IsPost(request.Method) &&
            (request.Path.StartsWithSegments("/api/auth/password") || request.Path.StartsWithSegments("/api/auth/login")
             || request.Path.StartsWithSegments("/api/users"));
        if (mutation) await sessions.Changes.WaitAsync(context.RequestAborted);
        try
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() != null)
            {
                await next(context);
                return;
            }
            var session = sessions.Find(context.User);
            if (session == null) { await context.ChallengeAsync(); return; }
            var lab = session.Lab;
            var metadata=context.GetEndpoint()?.Metadata;
            // Deferred handlers claim an atomic ticket or signal its cancellation.
            // Execute takes the session gate inside its wait budget before using the settings.
            bool deferred=metadata?.GetMetadata<DeferredExecution>()!=null;
            bool held=!deferred && !(HttpMethods.IsGet(request.Method) && metadata?.GetMetadata<ExecutionProgress>()!=null
                && !request.Headers.ContainsKey("X-Lab-Revision"));
            if(held) await lab.Gate.WaitAsync(context.RequestAborted);
            try
            {
                if (sessions.Current(session) is not { } account) { await context.ChallengeAsync(); return; }
                if (context.RequestServices.GetRequiredService<Accounts>().Local != null &&
                    (request.Path.StartsWithSegments("/api/users") || request.Path.StartsWithSegments("/api/auth/password")))
                {
                    await context.ForbidAsync();
                    return;
                }
                context.Items[typeof(LoginSession)] = session;
                context.Items[typeof(Account)] = account;
                if (request.Path.StartsWithSegments("/api/mock") || request.Path.StartsWithSegments("/api/retirement/approve")
                    || request.Path.StartsWithSegments("/api/retirement/execute"))
                    lab.RequireMock();
                if (request.Headers.TryGetValue("X-Lab-Revision", out var version) && version != lab.Revision.ToString())
                {
                    if(deferred) context.RequestServices.GetRequiredService<Audit>().Write(session.Owner,"IT.NoDml.Revision",false);
                    throw new OperationError("다른 화면에서 설정이 변경되었습니다. 화면을 새로 고치세요.");
                }
                await next(context);
            }
            finally { if(held) lab.Gate.Release(); }
        }
        finally { if (mutation) sessions.Changes.Release(); }
    }

    public sealed class Bootstrap { public string? Key { get; init; } }
    public sealed record Login(string LoginId, string Password);
    public sealed record Change(string Current, string Password);
    public sealed record Registration(string LoginId, string Display, string Password, bool Manager);
    public sealed record Edit(string Display, bool Enabled, bool Manager);
    public sealed record Reset(string Password);

    public static void MapAccess(this WebApplication app, Accounts users, Audit audit, LocalLaunch? launch)
    {
        app.MapGet("/api/auth/csrf", (HttpContext ctx, IAntiforgery csrf) =>
            new { signedIn = ctx.User.Identity?.IsAuthenticated == true, token = csrf.GetAndStoreTokens(ctx).RequestToken }).AllowAnonymous();

        async Task<IResult> SignIn(HttpContext ctx, Sessions sessions, Account user, string action)
        {
            var session = sessions.Start(user);
            var identity = new ClaimsIdentity(Scheme);
            identity.AddClaim(new(ClaimTypes.NameIdentifier, session.Key));
            if (user.Manager) identity.AddClaim(new("manager", "yes"));
            try
            {
                await ctx.SignInAsync(Scheme, new ClaimsPrincipal(identity),
                    new AuthenticationProperties { ExpiresUtc = session.Expires, IsPersistent = false });
                audit.Write(user.Id, action, true);
            }
            catch
            {
                await sessions.End(session);
                throw;
            }
            return Results.Ok(user.Summary());
        }

        if (launch != null)
        {
            app.MapPost("/api/auth/local", async (Bootstrap input, HttpContext ctx, Sessions sessions) =>
            {
                if (ctx.Request.Headers.Origin != launch.Address || ctx.Request.Host.Value != new Uri(launch.Address).Authority)
                    return Results.StatusCode(403);
                if (!launch.Consume(input.Key))
                {
                    audit.Write(null, "local", false);
                    return Results.Unauthorized();
                }
                return await SignIn(ctx, sessions, users.Local!, "local");
            }).AllowAnonymous();
        }

        app.MapGet("/api/auth/me", (HttpContext ctx) =>
        {
            var user = (Account)ctx.Items[typeof(Account)]!;
            return new { user.Id, user.Login, user.Display, user.Enabled, user.Manager, local = launch != null };
        });
        app.MapPost("/api/auth/logout", async (LoginSession s, Sessions sessions, HttpContext ctx) =>
        {
            await sessions.End(s, s);
            await ctx.SignOutAsync(Scheme);
            audit.Write(s.Owner, "logout", true);
            return new { done = true };
        });
        if (launch != null) return;

        app.MapPost("/api/auth/login", async (Login input, HttpContext ctx, Sessions sessions) =>
        {
            if (ctx.User.Identity?.IsAuthenticated == true) return Results.Conflict();
            var user = users.Verify(input.LoginId, input.Password);
            if (user == null)
            {
                audit.Write(null, "login", false);
                return Results.Unauthorized();
            }
            return await SignIn(ctx, sessions, user, "login");
        }).AllowAnonymous().RequireRateLimiting("login");

        app.MapPost("/api/auth/password", async (Change input, LoginSession s, Sessions sessions, HttpContext ctx) =>
        {
            var account = (Account)ctx.Items[typeof(Account)]!;
            if (users.Verify(account.Login, input.Current) == null)
            {
                audit.Write(s.Owner, "password", false);
                throw new OperationError("현재 프로그램 비밀번호를 확인하세요.", 400);
            }
            var changed = users.Update(s.Owner, password: input.Password ?? "");
            await sessions.Revoke(changed, s);
            await ctx.SignOutAsync(Scheme);
            audit.Write(s.Owner, "password", true);
            return new { done = true };
        });
        var admin = app.MapGroup("/api/users").RequireAuthorization("accounts");
        admin.MapGet("", () => users.Read().Select(a => a.Summary()));
        admin.MapGet("/audit", () => audit.Recent());
        admin.MapPost("", (Registration input, LoginSession s) =>
        {
            var user = users.Create(input.LoginId, input.Display, input.Password, input.Manager);
            audit.Write(s.Owner, "create", true, user.Id);
            return user.Summary();
        });
        admin.MapPost("/{id:guid}", async (Guid id, Edit input, LoginSession s, Sessions sessions) =>
        {
            var user = users.Update(id, input.Display, input.Enabled, input.Manager);
            await sessions.Revoke(user, s);
            audit.Write(s.Owner, user.Enabled ? "enable/edit" : "disable", true, id);
            return user.Summary();
        });
        admin.MapPost("/{id:guid}/reset", async (Guid id, Reset input, LoginSession s, Sessions sessions) =>
        {
            if (id == s.Owner) throw new OperationError("본인 비밀번호 변경을 사용하세요.", 400);
            var user = users.Update(id, password: input.Password ?? "");
            await sessions.Revoke(user, s);
            audit.Write(s.Owner, "reset", true, id);
            return user.Summary();
        });
    }
}
