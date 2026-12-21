using OperationsLab.Security;
using System.Text.Json;
using OperationsLab.Mock;
using OperationsLab.Retirement;
using OperationsLab.Infrastructure.SqlServer;

return await LabHost.RunAsync(args, url =>
{
    using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
        { UseShellExecute = true });
}, new ConnectionFactory());

public static class LabHost
{
    public static async Task<int> RunAsync(string[] args, Action<string> openBrowser, ISqlConnectionFactory factory,
        Action<WebApplication,string>? isolatedRoutes=null, bool sqlLab=false)
    {
        if (args is not ([] or ["--accounts"] or ["--init-admin"])) return 1;
        var personal = args.Length == 0;
        var isolated = isolatedRoutes != null;
        if (isolated && !personal) return 1;
        var address = !isolated ? LocalLaunch.Origin : sqlLab ? "http://localhost:15423" : "http://localhost:15422";
        var launch = personal ? new LocalLaunch(TimeProvider.System,address) : null;
        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrEmpty(local) || !Path.IsPathFullyQualified(local)) return 1;
        var directory = Path.Combine(local, "ITOperationsLab");
        var profile = personal && !isolated ? new ConnectionProfile(directory) : null;
        Accounts users;
        var audit = new Audit(directory);
        try
        {
            users = new Accounts(directory, personal);
            if (args is ["--init-admin"])
            {
                using (users)
                {
                    users.Initialize();
                    audit.Write(null, "initialize", true, users.Read().Single().Id);
                    Console.WriteLine("최초 관리자 등록 완료");
                }
                return 0;
            }
            _ = users.Read();
        }
        catch (OperationError error) { Console.Error.WriteLine(error.Message); return 1; }
        catch
        {
            Console.Error.WriteLine(personal ? "Local 저장 폴더 권한과 이미 실행 중인 서버를 확인하세요." :
                "계정 저장소와 실행 중인 서버를 확인하세요. 최초 등록은 --init-admin 명령으로만 가능합니다.");
            return 1;
        }
        using var lease = users;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
                ? AppContext.BaseDirectory : Directory.GetCurrentDirectory()
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Configure(new ConfigurationBuilder().Build());
            options.Listen(System.Net.IPAddress.Loopback, new Uri(address).Port);
            options.Limits.MaxRequestBodySize = 4096;
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            var json = options.SerializerOptions;
            json.PropertyNamingPolicy = new ColumnNamingPolicy();
            json.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
            json.PropertyNameCaseInsensitive = false;
            json.AllowDuplicateProperties = false;
        });
        builder.Services.AddSingleton(new SqlCatalog(Path.Combine(builder.Environment.ContentRootPath, "Retirement", "Sql")));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(users);
        if (isolated && sqlLab && launch!=null) builder.Services.AddSingleton(launch);
        builder.Services.AddSingleton(audit);
        builder.Services.AddAccess(personal,isolated,isolated && sqlLab);
        builder.Services.AddSingleton(factory);
        builder.Services.AddSingleton(new Checks(Path.Combine(builder.Environment.ContentRootPath, "Infrastructure", "SqlServer")));
        builder.Services.AddSingleton<RetirementRepository>();

        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var app = builder.Build();
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Host.Host is not ("localhost" or "localhost") ||
                (HttpMethods.IsPost(request.Method) && request.Headers.Origin.Count > 0 &&
                 request.Headers.Origin != $"{request.Scheme}://{request.Host}"))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'self'";
            context.Response.Headers.CacheControl = "no-store";
            try { await next(); }
            catch (OperationError ex)
            {
                context.Response.StatusCode = ex.Code;
                await context.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
            catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
            {
                context.Response.StatusCode = ex is BadHttpRequestException ? 400 : 503;
                var dbRequest = request.Path.StartsWithSegments("/api/settings") ||
                    request.Path.StartsWithSegments("/api/retirement");
                var message = dbRequest ? SqlErrors.Explain(ex) : "요청을 처리하지 못했습니다. 계정 저장소와 서버 상태를 확인하세요.";
                await context.Response.WriteAsJsonAsync(new { error = message });
            }
        });
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(Access.Protect);
        foreach (var file in new[] { personal ? "local.html" : "login.html", personal ? "local.js" : "login.js", "style.css", "logo.svg" })
            app.MapGet("/" + file, () => Results.File(Path.Combine(app.Environment.WebRootPath, file),
                file switch { "login.js" or "local.js" => "text/javascript", "logo.svg" => "image/svg+xml",
                    "style.css" => "text/css", _ => "text/html; charset=utf-8" })).AllowAnonymous();
        app.MapAccess(users, audit, launch);
        app.UseDefaultFiles();
        app.UseStaticFiles();
        if (isolatedRoutes != null) isolatedRoutes(app,directory);
        else MapBusiness(app,profile,audit);
        try { await app.StartAsync(); }
        catch (IOException)
        {
            Console.Error.WriteLine($"포트 {new Uri(address).Port}을 열 수 없습니다. 기존 프로그램을 확인하세요.");
            return 1;
        }
        if (app.Urls.Count != 1 || !app.Urls.Contains(address))
        {
            await app.StopAsync();
            return 1;
        }
        launch?.Open(openBrowser);
        await app.WaitForShutdownAsync();
        return 0;
    }

    private static void MapBusiness(WebApplication app, ConnectionProfile? profile, Audit audit)
    {
        var retirement = app.MapGroup("/api/retirement");
        retirement.MapPost("/preview", (Target target, LabEnvironment lab, CancellationToken ct) => lab.PreviewAsync(target, ct));
        retirement.MapPost("/approve", (Approval request, RetirementService service, LabEnvironment lab) =>
        {
            lab.RequireMock();
            return service.Approve(request);
        });
        retirement.MapPost("/execute", (Execution request, RetirementService service, LabEnvironment lab) =>
        {
            lab.RequireMock();
            return service.Execute(request);
        });
        app.MapGet("/api/settings", (LabEnvironment lab) => lab.Status(profile?.Exists == true));
        app.MapPost("/api/settings/disconnect", (LabEnvironment lab, LoginSession s) =>
        {
            lab.Disconnect();
            audit.Write(s.Owner, "disconnect", true);
            return lab.Status(profile?.Exists == true);
        });
        if (profile != null)
        {
            app.MapPost("/api/settings/connect", async (ConnectRequest request, LabEnvironment lab, LoginSession s, CancellationToken ct) =>
            {
                try { await lab.ConnectAsync(request, profile, ct); }
                catch { audit.Write(s.Owner, "db-test", false); throw; }
                audit.Write(s.Owner, "db-test", true);
                if (request.Saved || request.Remember)
                    audit.Write(s.Owner, request.Saved ? "profile-use" : "profile-save", true);
                return lab.Status(profile.Exists);
            });
            app.MapPost("/api/settings/forget", (Forget request, LabEnvironment lab, LoginSession s) =>
            {
                if (!request.Confirmed) throw new OperationError("삭제 확인이 필요합니다.", 400);
                lab.Disconnect();
                profile.Delete();
                audit.Write(s.Owner, "profile-delete", true);
                return lab.Status();
            });
        }
        else
        {
            app.MapPost("/api/settings", (SaveSettings request, LabEnvironment lab) =>
            {
                lab.Apply(request);
                return lab.Status();
            });
            app.MapPost("/api/settings/test", async (LabEnvironment lab, LoginSession s, CancellationToken ct) =>
            {
                try { await lab.TestAsync(ct); }
                catch { audit.Write(s.Owner, "db-test", false); throw; }
                audit.Write(s.Owner, "db-test", true);
                return lab.Status();
            });
            app.MapPost("/api/settings/schema", async (LabEnvironment lab, CancellationToken ct) =>
            {
                await lab.CheckSchemaAsync(ct);
                return lab.Status();
            });
        }
        app.MapGet("/api/mock/scenarios", () => MockStore.Scenarios.Select(s => new { s.EmpNo, s.Label }));
        app.MapPost("/api/mock/reset", (MockStore db, RetirementService service) =>
        {
            service.ResetMock(db.Reset);
            return Results.Ok(new { reset = true });
        });
    }
}

sealed record Forget(bool Confirmed);

// Keep source column names intact in JSON while using camelCase for UI fields.
sealed class ColumnNamingPolicy : JsonNamingPolicy
{
    public override string ConvertName(string name) =>
        name.Any(char.IsLower) ? CamelCase.ConvertName(name) : name;
}
