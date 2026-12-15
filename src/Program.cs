using System.Text.Json;
using OperationsLab.Mock;
using OperationsLab.Retirement;
using OperationsLab.Infrastructure.SqlServer;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5186");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 4096);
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
builder.Services.AddSingleton<MockStore>();
builder.Services.AddSingleton<IRetirementStore>(s => s.GetRequiredService<MockStore>());
builder.Services.AddSingleton<RetirementService>();
builder.Services.AddSingleton<ISqlConnectionFactory, ConnectionFactory>();
builder.Services.AddSingleton(new Checks(Path.Combine(builder.Environment.ContentRootPath, "Infrastructure", "SqlServer")));
builder.Services.AddSingleton<RetirementRepository>();
builder.Services.AddSingleton<LabEnvironment>();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var app = builder.Build();
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (request.Host.Host is not ("localhost" or "localhost") ||
        (HttpMethods.IsPost(request.Method) && (!request.HasJsonContentType() ||
         (request.Headers.Origin.Count > 0 && request.Headers.Origin != $"http://{request.Host}"))))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'self'";
    context.Response.Headers.CacheControl = "no-store";
    if (!request.Path.StartsWithSegments("/api")) { await next(); return; }
    var lab = context.RequestServices.GetRequiredService<LabEnvironment>();
    await lab.Gate.WaitAsync(context.RequestAborted);
    try
    {
        if (request.Path.StartsWithSegments("/api/mock") || request.Path.StartsWithSegments("/api/retirement/approve")
            || request.Path.StartsWithSegments("/api/retirement/execute"))
            lab.RequireMock();
        if (request.Headers.TryGetValue("X-Lab-Revision", out var version) && version != lab.Revision.ToString())
            throw new OperationError("다른 화면에서 설정이 변경되었습니다. 화면을 새로 고치세요.");
        await next();
    }
    catch (OperationError ex)
    {
        context.Response.StatusCode = ex.Code;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        context.Response.StatusCode = ex is BadHttpRequestException ? 400 : 503;
        await context.Response.WriteAsJsonAsync(new { error = SqlErrors.Explain(ex) });
    }
    finally { lab.Gate.Release(); }
});
app.UseDefaultFiles();
app.UseStaticFiles();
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
app.MapGet("/api/settings", (LabEnvironment lab) => lab.Status());
app.MapPost("/api/settings", (SaveSettings request, LabEnvironment lab) =>
{
    lab.Apply(request);
    return lab.Status();
});
app.MapPost("/api/settings/test", async (LabEnvironment lab, CancellationToken ct) =>
{
    await lab.TestAsync(ct);
    return lab.Status();
});
app.MapPost("/api/settings/schema", async (LabEnvironment lab, CancellationToken ct) =>
{
    await lab.CheckSchemaAsync(ct);
    return lab.Status();
});
app.MapGet("/api/mock/scenarios", () => MockStore.Scenarios.Select(s => new { s.EmpNo, s.Label }));
app.MapPost("/api/mock/reset", (MockStore db, RetirementService service) =>
{
    service.ResetMock(db.Reset);
    return Results.Ok(new { reset = true });
});
app.Run();

// Keep source column names intact in JSON while using camelCase for UI fields.
sealed class ColumnNamingPolicy : JsonNamingPolicy
{
    public override string ConvertName(string name) =>
        name.Any(char.IsLower) ? CamelCase.ConvertName(name) : name;
}
