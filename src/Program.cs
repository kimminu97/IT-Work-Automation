using System.Text.Json;
using OperationsLab.Mock;
using OperationsLab.Retirement;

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
    try { await next(); }
    catch (OperationError ex)
    {
        context.Response.StatusCode = ex.Code;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
var retirement = app.MapGroup("/api/retirement");
retirement.MapPost("/preview", (Target target, RetirementService service) => service.Preview(target));
retirement.MapPost("/approve", (Approval request, RetirementService service) => service.Approve(request));
retirement.MapPost("/execute", (Execution request, RetirementService service) => service.Execute(request));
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
