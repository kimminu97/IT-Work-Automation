using System.Diagnostics;
using OperationsLab.Retirement;

namespace OperationsLab.Infrastructure.SqlServer;

// Requests that access this session-local configuration are serialized in Program.cs.
public sealed class LabEnvironment(RetirementService mock, ISqlConnectionFactory factory,
    Checks checks, RetirementRepository repository)
{
    public const string ReadOnlyMessage = "현재 MSSQL 조회 연동 단계입니다. 실제 데이터 변경 기능은 제공되지 않습니다.";
    public SemaphoreSlim Gate { get; } = new(1,1);
    private SqlServerSettings settings = new();
    private string? password;
    private ConnectionTest? test;
    private ColumnInfo[]? schema;
    public Guid Revision { get; private set; } = Guid.NewGuid();
    public bool IsMock => settings.Mode == "Mock";
    public object Status(bool saved = false) => new { saved, settings, targetDatabase = SqlCatalog.Database, revision = Revision, test, schema, warning = Checks.Warning(schema) };

    private Task<ISqlSession> OpenITAsync(CancellationToken ct) =>
        factory.OpenAsync(settings, password, SqlCatalog.Database, ct);

    public void Apply(SaveSettings input)
    {
        if (input.Settings == null) throw new OperationError("환경 설정이 필요합니다.", 400);
        input.Settings.Validate(input.Password);
        settings = input.Settings.Mode == "Mock" ? new() : input.Settings;
        password = settings.Auth == "Sql" ? input.Password : null;
        mock.Invalidate();
        ClearConnection();
    }

    public async Task ConnectAsync(ConnectRequest request, ConnectionProfile profile, CancellationToken ct)
    {
        if (request.Saved && (request.Input != null || request.Remember))
            throw new OperationError("저장 정보와 직접 입력을 함께 사용할 수 없습니다.", 400);
        if (!request.Saved && request.Input?.Settings?.Mode != "MSSQL")
            throw new OperationError("MSSQL 접속 정보를 입력하세요.", 400);
        // A failed profile read must not leave an earlier connection marked ready.
        ClearConnection();
        mock.Invalidate();
        var input = request.Saved ? profile.Load() : request.Input!;
        if (input.Settings.Auth == "Windows" && (!string.IsNullOrEmpty(input.Password) || !string.IsNullOrEmpty(input.Settings.Login)))
            throw new OperationError("Windows 인증에는 SQL 계정을 입력할 수 없습니다.", 400);
        Apply(input);
        await TestAsync(ct);
        await CheckSchemaAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (request.Remember) profile.Save(input);
    }

    public void Disconnect() => Apply(new SaveSettings { Settings = new() });

    private void ClearConnection()
    {
        test = null;
        schema = null;
        Revision = Guid.NewGuid();
    }

    public void RequireMock()
    {
        if (!IsMock) throw new OperationError(ReadOnlyMessage, 403);
    }

    public async Task TestAsync(CancellationToken ct)
    {
        if (IsMock) throw new OperationError("MSSQL 설정을 먼저 적용하세요.");
        ClearConnection();
        var timer = Stopwatch.StartNew();
        await using var session = await OpenITAsync(ct);
        var identity = await Verify(session, ct);
        test = new(identity, timer.ElapsedMilliseconds);
    }

    private async Task<ServerIdentity> Verify(ISqlSession session, CancellationToken ct)
    {
        var identity = await checks.Identify(session, settings.CommandTimeout, ct);
        if (identity.Database != SqlCatalog.Database || (test != null && identity != test.Identity))
        {
            ClearConnection();
            throw new OperationError($"연결된 서버 또는 DB가 달라졌습니다. 기본 DB가 {SqlCatalog.Database}인지 확인하고 연결 테스트와 스키마 확인을 다시 진행하세요.");
        }
        return identity;
    }

    public async Task CheckSchemaAsync(CancellationToken ct)
    {
        if (test == null) throw new OperationError("먼저 연결 테스트를 완료하세요.");
        schema = null;
        Revision = Guid.NewGuid();
        await using var session = await OpenITAsync(ct);
        await Verify(session, ct);
        schema = await checks.Schema(session, settings.CommandTimeout, ct);
    }

    public async Task<Review> PreviewAsync(Target target, CancellationToken ct)
    {
        if (IsMock) return mock.Preview(target);
        if (test == null || schema == null)
            throw new OperationError("환경 설정에서 연결 테스트와 스키마 확인을 완료하세요.");
        target.Validate(mock: false);
        await using var session = await OpenITAsync(ct);
        var identity = await Verify(session, ct);
        return await repository.ReadAsync(session, identity, schema, settings.CommandTimeout, target, ct);
    }
}
