using System.IO.Pipes;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Account = OperationsLab.Retirement.Account;
using OperationsLab.Security;
using Microsoft.Extensions.DependencyInjection;
using OperationsLab.Retirement;
using OperationsLab.Mock;
using OperationsLab.Infrastructure.SqlServer;

if (args is ["history-crash", var crashRoot, var stage])
{
    HistoryTests.Crash(crashRoot,stage);
    return;
}

if (args is ["local-browser", var pipeName])
{
    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    Environment.ExitCode = LabHost.RunAsync([], url =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
        pipe.Write(System.Text.Encoding.UTF8.GetBytes(url));
        pipe.Flush();
    }, new FakeSql { EmployeeName="가상<em>직원</em>", FixedSchema=true, Department="      ",
        MainDepartment="      ", NoDays=true }).GetAwaiter().GetResult();
    return;
}

if (args is ["fixture", var path])
{
    using var accounts = new OperationsLab.Security.Accounts(path);
    accounts.Create("fixture", "관리 담당", Console.ReadLine()!, true, true);
    return;
}

var store = new MockStore();
var clock = new TestClock();
var directory = Path.Combine(AppContext.BaseDirectory, "Retirement", "Sql");
var catalog = new SqlCatalog(directory);
var service = new RetirementService(store, clock, catalog);
var normal = new Target("9901001", "2026-03-31");
int passed = 0;

void Test(string label, Action body)
{
    service.ResetMock(store.Reset);
    body();
    Console.WriteLine($"PASS  {label}");
    passed++;
}
void Assert(bool condition)
{
    if (!condition) throw new Exception("Assertion failed");
}
void Denied(Action task, string contains)
{
    try { task(); }
    catch (OperationError e) when (e.Message.Contains(contains)) { return; }
    throw new Exception("Unexpected success");
}
Snapshot All(string id = "9901001") => store.Transaction(db => db.Read(new(id, "0001-01-01")));
Approval Confirm(Review review) => new(review.Target, review.Token!.Value, review.Sql.Version, true);
Execution Request(Review review, RetirementService? owner = null) =>
    new(review.Target, (owner ?? service).Approve(Confirm(review)).Token, true);
Receipt Run(Target t) => service.Execute(Request(service.Preview(t)));

Test("정상 처리와 재조회 검증", () =>
{
    var plan = service.Preview(normal);
    Assert(plan.Planned == new Counts(1,5,1));
    Assert(plan.Data.Days.Select(d => d.Field050).SequenceEqual(["20260405","20260404","20260403","20260402","20260401"]));
    var result = service.Execute(Request(plan));
    Assert(result.Actual == plan.Planned && result.Current.Status == "completed");
    Assert(result.Current.Data.People.Single() == new Hr("9901001","71","20260331",""));
    Assert(result.Current.Data.Accounts.Single() == new Account("M9901001","","N"));
    Assert(result.Current.Data.Days.Length == 0);
});
Test("근태 삭제 대상 0건", () =>
    Assert(Run(normal with { EmpNo = "9901002" }).Actual == new Counts(1,0,1)));
foreach (var (id, status, reason) in new[] {
    ("9999999","missing","인사정보가 없습니다"), ("9901003","review","계정이 존재하지 않습니다"),
    ("9901004","completed","이미 퇴사"), ("9901005","review","인사정보가 2건"),
    ("9901006","review","계정이 2건"), ("9901007","partial","일부 항목") })
{
    Test(reason, () =>
    {
        var plan = service.Preview(normal with { EmpNo = id });
        Assert(plan.Status == status && plan.Message.Contains(reason) && (plan.Token != null) == (status == "partial"));
        Assert(plan.Planned == new Counts(plan.Data.People.Length,plan.Data.Days.Length,plan.Data.Accounts.Length));
        Denied(() => service.Execute(new(plan.Target, Guid.NewGuid(), true)), "유효하지");
    });
}
Test("퇴사일 당일 유지", () =>
{
    Run(normal);
    Assert(All().Days.Any(d => d.Field050 == "20260331"));
});
Test("퇴사일 이전 유지", () =>
{
    Run(normal);
    Assert(All().Days.Any(d => d.Field050 == "20260330"));
});
Test("다른 사원의 모든 데이터 유지", () =>
{
    var others = MockStore.Scenarios.Skip(1).ToDictionary(s => s.EmpNo, s => All(s.EmpNo));
    Run(normal);
    Assert(others.All(kv => kv.Value.Matches(All(kv.Key))));
});
Test("계정 변경 중 오류로 전체 롤백", () =>
{
    var before = All("9901008");
    Denied(() => Run(normal with { EmpNo = "9901008" }), "전체 롤백");
    Assert(before.Matches(All("9901008")));
});
Test("조회 이후 날짜 또는 사원 변경 거부", () =>
{
    foreach (var changed in new[]{normal with { RetireDate = "2026-04-01" }, normal with { EmpNo = "9901002" }})
    {
        var request = Request(service.Preview(normal));
        Denied(() => service.Execute(request with { Target = changed }), "유효하지");
    }
    Assert(All().Days.Length == 7);
});
Test("완료 후 재실행 차단 및 다른 날짜 조회", () =>
{
    var request = Request(service.Preview(normal));
    service.Execute(request);
    Denied(() => service.Execute(request), "유효하지");
    var again = service.Preview(normal with { RetireDate = "2026-03-01" });
    Assert(again.Status == "partial" && again.Token != null && again.Data.Days.Length == 2);
    Assert(service.Preview(normal).Token == null);
});
Test("조회 후 근태 원본 변경 감지", () =>
{
    var request = Request(service.Preview(normal));
    store.Transaction(db => db.DeleteAttendance(normal with { RetireDate = "2026-04-04" }));
    var changed = All();
    Denied(() => service.Execute(request), "데이터가 변경");
    Assert(changed.Matches(All()));
});
Test("실제 삭제 건수 불일치 시 전체 롤백", () =>
{
    var faulty = new RetirementService(new FaultyStore(store, "count"),clock,catalog);
    var before = All();
    Denied(() => faulty.Execute(Request(faulty.Preview(normal), faulty)), "전체 롤백");
    Assert(before.Matches(All()));
});
Test("입력 검증", () =>
{
    foreach (var invalid in new[] {normal with { EmpNo = "12'3" },normal with { EmpNo = "" },
        normal with { RetireDate = "2026-02-29" },normal with { RetireDate = "20260401" }})
        Denied(() => service.Preview(invalid), "입력");
    var req = Request(service.Preview(normal));
    Denied(() => service.Execute(req with { Confirmed = false }), "확인");
});
Test("선행 0을 유지하고 80건 삭제", () =>
{
    var plan = service.Preview(normal with { EmpNo = "0001009" });
    Assert(plan.Target.UserId() == "M0001009" && plan.Target.SqlDate() == "20260331");
    Assert(service.Execute(Request(plan)).Actual.Days == 80);
});
Test("만료 및 초기화 후 이전 조회 무효", () =>
{
    var req = Request(service.Preview(normal));
    clock.Now = clock.Now.AddMinutes(15);
    Denied(() => service.Execute(req), "유효하지");
    req = Request(service.Preview(normal));
    Run(normal);
    service.ResetMock(store.Reset);
    Assert(All().Days.Length == 7);
    Denied(() => service.Execute(req), "유효하지");
});
Test("두 탭의 동시 실행 중 한 번만 성공", () =>
{
    var requests = new[]{ Request(service.Preview(normal)), Request(service.Preview(normal)) };
    int committed = 0;
    Parallel.ForEach(requests, request =>
    {
        try { service.Execute(request); Interlocked.Increment(ref committed); }
        catch (OperationError error) when (error.Message.Contains("데이터가 변경")) { }
    });
    Assert(committed == 1);
});
Snapshot[] Everyone() => MockStore.Scenarios.Select(s => All(s.EmpNo)).ToArray();
void Unchanged(Snapshot[] before) =>
    Assert(before.Zip(Everyone()).All(pair => pair.First.Matches(pair.Second)));

Test("빌드 출력의 6개 파일과 미리보기 원문 일치", () =>
{
    var sql = service.Preview(normal).Sql;
    var steps = sql.Reads.Concat(sql.Writes).ToArray();
    Assert(Directory.GetFiles(directory,"*.sql").Length == 6);
    Assert(steps.Select(s => s.File).SequenceEqual(["SelectEmployee.sql","SelectAttendance.sql","SelectAccount.sql",
        "UpdateEmployee.sql","DeleteAttendance.sql","UpdateAccount.sql"]));
    foreach (var step in steps)
        Assert(step.Text == File.ReadAllText(Path.Combine(directory,step.File)));
});
Test("Original.sql에서 승인된 두 SELECT 목록만 변경", () =>
{
    var reference = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Reference","Original.sql")).Trim()
        .Replace("SELECT Field025, Field026, Field029, *\n", "SELECT *\n")
        .Replace("SELECT Field093, Field092, *\n", "SELECT *\n");
    var sql = catalog.Load(normal);
    var statements = sql.Reads.Zip(sql.Writes).SelectMany(pair => new[]{pair.First, pair.Second});
    Assert(string.Join("\n\n",statements.Select(s => s.Text.TrimEnd())) == reference);
});
Test("선행 0 포함 파라미터와 SQL 본문 분리", () =>
{
    var t = new Target("0001009", "2028-02-29");
    var plan = service.Preview(t).Sql;
    var other = catalog.Load(normal);
    Assert(plan.Bindings == new Bindings("0001009","20280229","M0001009"));
    Assert(plan.Version == other.Version);
    foreach (var (a,b) in plan.Reads.Concat(plan.Writes).Zip(other.Reads.Concat(other.Writes)))
    {
        Assert(a.Text == b.Text && !a.Text.Contains(t.EmpNo) && !a.Text.Contains(t.SqlDate()));
        Assert(a.Parameters.All(name => a.Text.Contains(name)));
    }
});
Test("최종 확인 없는 실행·버전 변조·조회 토큰 직접 실행 차단", () =>
{
    var before = Everyone();
    var review = service.Preview(normal);
    Denied(() => service.Approve(Confirm(review) with { Confirmed = false }),"확인");
    Denied(() => service.Execute(new(normal, review.Token!.Value, true)), "유효하지");
    Denied(() => service.Approve(Confirm(service.Preview(normal)) with { Version = "unknown" }), "버전");
    var ready = service.Preview(normal);
    var approved = Request(ready);
    Denied(() => service.Approve(Confirm(ready)), "유효하지");
    Denied(() => service.Execute(approved with { Confirmed = false }), "확인");
    Unchanged(before);
});
Test("승인 이전 대상 변경 시 거부", () =>
{
    var review = service.Preview(normal);
    store.Transaction(db => db.DeleteAttendance(normal));
    var before = Everyone();
    Denied(() => service.Approve(Confirm(review)), "데이터가 변경");
    Unchanged(before);
});

foreach (var fault in new[]{"hr","days","account","wrongRows","extra"})
{
    Test($"단계 오류 또는 변경 대상 불일치 시 모든 행 복원 ({fault})", () =>
    {
        var faulty = new RetirementService(new FaultyStore(store,fault),clock,catalog);
        var request = Request(faulty.Preview(normal),faulty);
        var before = Everyone();
        Denied(() => faulty.Execute(request),fault is "wrongRows" or "extra" ? "전체 롤백" : "강제 오류");
        Unchanged(before);
    });
}

void InSqlCopy(Action<string, RetirementService> test)
{
    var temp = Directory.CreateTempSubdirectory("lab-sql-");
    try
    {
        foreach (var file in Directory.GetFiles(directory,"*.sql"))
            File.Copy(file,Path.Combine(temp.FullName,Path.GetFileName(file)));
        test(temp.FullName, new RetirementService(store,clock,new SqlCatalog(temp.FullName)));
    }
    finally { temp.Delete(true); }
}

Test("승인 후 파일 누락 시 실행 차단 (6개 각각)", () => InSqlCopy((dir,svc) =>
{
    var before = Everyone();
    foreach (var file in Directory.GetFiles(dir,"*.sql"))
    {
        var req = Request(svc.Preview(normal),svc);
        File.Move(file,file+".absent");
        Denied(() => svc.Execute(req),"읽을 수 없습니다");
        Denied(() => svc.Preview(normal),"읽을 수 없습니다");
        File.Move(file+".absent",file);
        Denied(() => svc.Execute(req), "유효하지");
    }
    Unchanged(before);
}));
Test("조회 후 읽기 SQL 변경 시 승인 거부", () => InSqlCopy((dir,svc) =>
{
    var before = Everyone();
    var approval = Confirm(svc.Preview(normal));
    File.AppendAllText(Path.Combine(dir,"SelectAccount.sql")," ");
    Denied(() => svc.Approve(approval),"승인되지");
    Unchanged(before);
}));
Test("승인 이후 SQL 변조와 신규 조회 모두 거부", () => InSqlCopy((dir,svc) =>
{
    var before = Everyone();
    var req = Request(svc.Preview(normal),svc);
    var file = Path.Combine(dir,"DeleteAttendance.sql");
    var bytes = File.ReadAllBytes(file);
    File.AppendAllText(file,"-- invalidated");
    Denied(() => svc.Execute(req),"승인되지");
    Denied(() => svc.Preview(normal),"승인되지");
    File.WriteAllBytes(file,bytes);
    Denied(() => svc.Execute(req),"유효하지");
    Unchanged(before);
}));
Test("SQL 파일 간 내용 교체 차단", () => InSqlCopy((dir,svc) =>
{
    var req = Request(svc.Preview(normal),svc);
    var before = Everyone();
    var a = Path.Combine(dir,"UpdateEmployee.sql");
    var b = Path.Combine(dir,"UpdateAccount.sql");
    var bytes = File.ReadAllBytes(a);
    File.Copy(b,a,true);
    File.WriteAllBytes(b,bytes);
    Denied(() => svc.Execute(req),"승인되지");
    Unchanged(before);
}));
var checks = new Checks(Path.Combine(AppContext.BaseDirectory, "Infrastructure", "SqlServer"));
var target = new Target("0001009","2026-03-31");
var settings = new SqlServerSettings(Mode:"MSSQL", Server:"fixture.invalid");
var input = new SaveSettings { Settings = settings };
LabEnvironment Lab(FakeSql fake) => new(service, fake, checks, new RetirementRepository(catalog));
Review Preview(LabEnvironment lab) => lab.PreviewAsync(target,default).GetAwaiter().GetResult();
LabEnvironment Connected(FakeSql fake)
{
    var lab = Lab(fake);
    lab.Apply(input);
    lab.TestAsync(default).GetAwaiter().GetResult();
    lab.CheckSchemaAsync(default).GetAwaiter().GetResult();
    return lab;
}
Test("기본 Mock과 MSSQL 설정·연결·스키마 단계 구분", () =>
{
    var fake = new FakeSql();
    var lab = Lab(fake);
    Assert(lab.IsMock && Preview(lab).Token != null && fake.Opens == 0);
    Denied(() => lab.Apply(new() { Settings = settings with { Server = "" } }), "서버");
    lab.Apply(input);
    Denied(() => Preview(lab),"스키마");
    lab.TestAsync(default).GetAwaiter().GetResult();
    Denied(() => Preview(lab),"스키마");
    Assert(fake.Commands.Count == 1 && fake.Commands[0].Text.Contains("SERVERPROPERTY"));
    lab.CheckSchemaAsync(default).GetAwaiter().GetResult();
    Assert(fake.Commands.Count(c => c.Text.Contains("INFORMATION_SCHEMA")) == 1);
});
Test("연결 실패 후에도 MSSQL 유지, 암호와 원본 오류 제외", () =>
{
    var fake = new FakeSql { Offline = true };
    var lab = Lab(fake);
    var sentinel = Guid.NewGuid().ToString();
    lab.Apply(new(){ Settings = settings with { Auth="Sql",Login="fixture" }, Password=sentinel });
    try { lab.TestAsync(default).GetAwaiter().GetResult(); throw new Exception("unexpected success"); }
    catch (InvalidOperationException ex) { Assert(!SqlErrors.Explain(ex).Contains(ex.Message)); }
    Assert(!lab.IsMock && !System.Text.Json.JsonSerializer.Serialize(lab.Status()).Contains(sentinel));
    Denied(() => Preview(lab),"스키마");
    Denied(lab.RequireMock,"조회 연동");
});
Test("검증된 조회 원문 3개와 SqlCommand, 파라미터·선행 0·날짜 타입", () =>
{
    var fake = new FakeSql();
    var result = Preview(Connected(fake));
    Assert(result.Sql.Version != catalog.Load(target).Version && result.Token == null && !result.CanSimulate);
    Assert(fake.Commands.Count == 7);
    var reads = fake.Commands.Skip(4).ToArray();
    for (int i=0; i<3; i++)
    {
        var (text,args) = reads[i];
        var step = result.Sql.Reads[i];
        Assert(ReferenceEquals(text,step.Text) && text == File.ReadAllText(Path.Combine(directory,step.File)));
        Assert(args.Select(p => p.ParameterName).SequenceEqual(step.Parameters));
        Assert(!text.Contains(target.EmpNo));
    }
    Assert((string)reads[0].Args[0].Value == "0001009" && reads[0].Args[0].Size == 32);
    Assert((string)reads[2].Args[0].Value == "M0001009");
    Assert(reads[1].Args[1].SqlDbType == System.Data.SqlDbType.DateTime2
        && (DateTime)reads[1].Args[1].Value == new DateTime(2026,3,31));
    Assert(result.Trace!.Runs.All(r=>r.Rows == 1 && r.Success) && result.Trace.Warning != null);
});
Test("중복 컬럼은 앞쪽 명시값 우선, 미확인 정보·민감 컬럼 제외", () =>
{
    var result = Preview(Connected(new FakeSql()));
    Assert(result.Data.Info == null && result.Data.People.Single().Field025 == "71");
    Assert(result.Data.Accounts.Single().Field092 == "N" && result.Data.Days.Length == 1 && result.Status == "partial");
    var json = System.Text.Json.JsonSerializer.Serialize(result);
    Assert(!json.Contains("do-not-return") && !json.Contains("wrong") && !json.Contains("PASSWORD"));
});
Test("알 수 없는 인사 코드와 계정 누락에도 근태 조회", () =>
{
    var result = Preview(Connected(new FakeSql { Code = "ZX", MissingAccount = true }));
    Assert(result.Data.People.Single().Field025 == "ZX" && result.Status == "review");
    Assert(result.Planned == new Counts(1,1,0) && result.Trace!.Runs[2].Rows == 0);
});
Test("문자 날짜는 yyyyMMdd로 바인딩, 숫자 사번의 선행 0 손실 차단", () =>
{
    var fake = new FakeSql { DateType = "char" };
    var result = Preview(Connected(fake));
    Assert((string)fake.Commands[5].Args[1].Value == "20260331");
    Denied(() => Parameters.Bind("@EmpNo","dbo.Personnel", result.Sql.Bindings,
        [new("Personnel","Field002","int",null,10,0,null,false)]),"보존");
    Denied(() => Parameters.Bind("@Other","dbo.Personnel",result.Sql.Bindings,[]),"등록되지");
});
foreach (var part in new[]{"server","database"})
    Test("접속 대상 변경 후 재확인 " + part, () =>
    {
        var fake = new FakeSql();
        var lab = Connected(fake);
        if (part == "server") fake.Server = "different"; else fake.Database = "different";
        Denied(() => Preview(lab),"달라졌습니다");
        Denied(() => Preview(lab),"스키마");
        Assert(fake.Commands.Count == 4);
    });
Test("중간 SELECT 실패 시 실패 내역과 미실행 구분, 민감 오류 차단", () =>
{
    var result = Preview(Connected(new FakeSql { FailAttendance = true }));
    Assert(result.Status == "failed" && result.Trace!.Runs.Length == 2 && !result.Trace.Runs[1].Success);
    Assert(!result.Message.Contains("do-not-return") && result.Data.People.Length == 0);
});
Test("환경 및 설정 적용 시 기존 조회·승인과 스키마 무효화", () =>
{
    var lab = Lab(new FakeSql());
    var review = service.Preview(normal);
    var permit = Request(service.Preview(normal));
    lab.Apply(input);
    Denied(() => service.Execute(permit),"유효하지");
    Denied(() => service.Approve(Confirm(review)),"유효하지");
    lab.TestAsync(default).GetAwaiter().GetResult();
    lab.CheckSchemaAsync(default).GetAwaiter().GetResult();
    lab.Apply(new(){ Settings = settings with { CommandTimeout = 21 } });
    Denied(() => Preview(lab),"스키마");
});
Test("MSSQL 파일 변경 및 누락 시 조회 차단", () => InSqlCopy((dir,_) =>
{
    var sql = new SqlCatalog(dir);
    File.AppendAllText(Path.Combine(dir,"SelectEmployee.sql")," ");
    Denied(() => sql.LoadReadOnly(target),"승인되지");
    File.Delete(Path.Combine(dir,"SelectAccount.sql"));
    Denied(() => sql.LoadReadOnly(target),"읽을 수 없습니다");
}));
Test("Mock 부분 처리 경고 및 같은 대상 재실행 방지", () =>
{
    var partial = normal with { EmpNo = "9901007" };
    Assert(service.Preview(partial).Status == "partial");
    Assert(Run(partial).Actual.Days == 5 && service.Preview(partial).Token == null);
});
Test("IT 연결 테스트·스키마·조회가 동일한 InitialCatalog 사용", () =>
{
    var fake = new FakeSql();
    var result = Preview(Connected(fake));
    Assert(fake.Catalogs.SequenceEqual(["LocalDatabase","LocalDatabase","LocalDatabase"]));
    using var unopened = ConnectionFactory.CreateConnection(settings, null, fake.Catalogs[0]);
    Assert(unopened.State == System.Data.ConnectionState.Closed && unopened.Database == "LocalDatabase");
    Assert(result.Sql.Database == unopened.Database && result.Trace!.Database == unopened.Database);
});
Test("첫 연결부터 잘못된 기본 DB 거부", () =>
{
    var fake = new FakeSql { Database = "other" };
    var lab = Lab(fake);
    lab.Apply(input);
    Denied(() => lab.TestAsync(default).GetAwaiter().GetResult(),"LocalDatabase");
    Denied(() => lab.CheckSchemaAsync(default).GetAwaiter().GetResult(),"연결 테스트");
    Assert(fake.Commands.Count == 1);
});
Test("VARCHAR(7) 오입력이 기존 사원번호로 잘리지 않고 세 조회 모두 0건", () =>
{
    var fake = new FakeSql { ShortKeys = true };
    var lab = Connected(fake);
    var match = Preview(lab);
    Assert(match.Data.People.Single() == new Hr("0001009","71","20260331","D201"));
    Assert(match.Data.Accounts.Single() == new Account("M0001009","D201","N"));
    Assert(match.Data.Info == null && !System.Text.Json.JsonSerializer.Serialize(match).Contains("do-not-return"));
    const string typo = "00010098";
    var result = lab.PreviewAsync(new(typo,target.RetireDate),default).GetAwaiter().GetResult();
    Assert(result.Status == "missing" && result.Trace!.Runs.All(r => r.Success && r.Rows == 0));
    var args = fake.Commands.TakeLast(3).Select(c => c.Args[0]).ToArray();
    Assert(args.Select(p => (string)p.Value).SequenceEqual([typo,typo,"M"+typo]));
    Assert(args.Select(p => p.Size).SequenceEqual([32,32,33]));
});
foreach (var type in new[]{"char","varchar","nchar","nvarchar"})
    Test($"{type} 조회 키 정상·초과·선행 0·긴 입력·MAX 원문 유지", () =>
    {
        var expected = type.StartsWith('n') ? System.Data.SqlDbType.NVarChar : System.Data.SqlDbType.VarChar;
        foreach (var value in new[] {"2259053","22590538","0259053",new string('0',65)})
        foreach (var length in new[]{7,64,-1})
        {
            var values = new Bindings(value,"20260331","M"+value);
            ColumnInfo[] cols = [new("Personnel","Field002",type,length,null,null,null,false),
                                 new("Accounts","Field085",type,length,null,null,null,false)];
            var emp = Parameters.Bind("@EmpNo","dbo.Personnel",values,cols);
            var user = Parameters.Bind("@UserId","dbo.Accounts",values,cols);
            Assert(emp.SqlDbType == expected && user.SqlDbType == expected);
            Assert((string)emp.Value == value && (string)user.Value == "M"+value);
            Assert(emp.Size == (length == -1 ? -1 : Math.Max(length, Math.Max(32,value.Length))));
            Assert(user.Size == (length == -1 ? -1 : Math.Max(length, Math.Max(33,value.Length+1))));
        }
    });
Test("유니코드 입력 보존과 변환 손실·빈 입력 차단", () =>
{
    var values = new Bindings("가001","20260331","M가001");
    var col = new ColumnInfo("Personnel","Field002","nchar",3,null,null,null,false);
    Assert((string)Parameters.Bind("@EmpNo","dbo.Personnel",values,[col]).Value == values.EmpNo);
    Denied(() => Parameters.Bind("@EmpNo","dbo.Personnel",values,[col with { Type="varchar" }]),"코드 페이지");
    Denied(() => (target with { EmpNo=" " }).Validate(false),"입력");
});
Test("Phase 3 변경문 3개 개별 SHA-256 유지", () =>
{
    Assert(catalog.LoadReadOnly(target).Writes.Select(s => s.Hash).SequenceEqual([
        "B2592074AD77251777687DAFDB6799D1D46534CF120920048A9FB45B47637120",
        "BC1E0028E5795C27A9E87C5FE990AD3EC395D79A0BE6630452681E4CC2046AB8",
        "A0AF9D8D19AC703DF2E72AE7773D26AFB65588438D4E941088AFF6B3066216DE"]));
});
Test("연결 해제 시 연결·스키마·설정 버전 초기화", () =>
{
    var fake = new FakeSql();
    var lab = Connected(fake);
    var revision = lab.Revision;
    lab.Disconnect();
    Assert(lab.IsMock && lab.Revision != revision);
    var status = System.Text.Json.JsonSerializer.SerializeToElement(lab.Status());
    Assert(status.GetProperty("test").ToString() == "" && status.GetProperty("schema").ToString() == "");
    var count = fake.Opens;
    Denied(() => lab.TestAsync(default).GetAwaiter().GetResult(), "먼저 적용");
    Assert(fake.Opens == count);
});
Test("세션 유효기간·DB 비활동 유지·동시 종료 대기·중지 시 정리", () =>
{
    var path = Directory.CreateTempSubdirectory("lab-user-");
    try
    {
        using var users = new Accounts(path.FullName);
        var password = Guid.NewGuid().ToString();
        var user = users.Create("one", "One", password, true, true);
        var other = users.Create("two", "Two", password, false);
        Assert(user.Hash != other.Hash && users.Verify("two", password) == other);
        var timer = new TestClock();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(timer).AddSingleton(catalog)
            .AddSingleton<ISqlConnectionFactory>(new FakeSql()).AddSingleton(checks)
            .AddSingleton<RetirementRepository>().BuildServiceProvider();
        using var sessions = new Sessions(users, services, timer);
        var a = sessions.Start(user);
        var b = sessions.Start(other);
        var c = sessions.Start(other);
        foreach (var session in new[] {a,b,c})
            session.Lab.Apply(new SaveSettings { Settings = settings with { Auth="Sql", Login="fixture" }, Password=password });
        timer.Now = timer.Now.AddHours(7);
        Assert(sessions.Current(a) != null && !a.Lab.IsMock);
        a.Lab.Gate.Wait();
        var ending = sessions.End(a);
        Assert(!ending.IsCompleted && sessions.Current(a) == null);
        a.Lab.Gate.Release();
        ending.GetAwaiter().GetResult();
        Assert(a.Lab.IsMock && !b.Lab.IsMock);
        sessions.Revoke(users.Update(other.Id,enabled:false),a).GetAwaiter().GetResult();
        Assert(b.Lab.IsMock && c.Lab.IsMock && sessions.Current(b) == null);
        var last = sessions.Start(user);
        timer.Now = timer.Now.AddHours(8);
        Assert(sessions.Current(last) == null);
    }
    finally { path.Delete(true); }
});
Test("활동 로그 크기 및 최근 100건 제한", () =>
{
    var path = Directory.CreateTempSubdirectory("lab-audit-");
    try
    {
        var audit = new Audit(path.FullName);
        for (int i=0; i<110; i++) audit.Write(null, new string('a', 22000), true);
        Assert(path.GetFiles().Length == 2 && path.GetFiles().All(f => f.Length <= 1048576));
        for (int i=0; i<105; i++) audit.Write(null, "login", true);
        Assert(audit.Recent().Length == 100);
    }
    finally { path.Delete(true); }
});
Test("Local 일회용 키 원자적 소비·오류·재사용·만료", () =>
{
    var timer = new TestClock();
    var launch = new LocalLaunch(timer);
    string key = "";
    void Capture(string url)
    {
        var uri = new Uri(url);
        Assert(uri.Query == "" && uri.GetLeftPart(UriPartial.Authority) == LocalLaunch.Origin);
        key = uri.Fragment[1..];
        Assert(key.Length == 64);
    }
    launch.Open(Capture);
    Assert(!launch.Consume("bad") && !launch.Consume(new string('0', 64)));
    Assert(Enumerable.Range(0, 20).AsParallel().Count(_ => launch.Consume(key)) == 1);
    Assert(!launch.Consume(key));
    launch.Open(Capture);
    timer.Now = timer.Now.AddSeconds(60);
    Assert(!launch.Consume(key));
});
Test("Local 기존 계정 보존·사용자 파일 없이 시작", () =>
{
    var temp = Directory.CreateTempSubdirectory("lab-local-");
    try
    {
        var file = Path.Combine(temp.FullName, "users.json");
        using (var local = new Accounts(temp.FullName, true))
            Assert(local.Local is { Manager: false } && !File.Exists(file));
        File.WriteAllText(file,"unrelated");
        using (var local = new Accounts(temp.FullName, true))
            Assert(local.Read().Single() == local.Local);
        Assert(File.ReadAllText(file) == "unrelated");
    }
    finally { temp.Delete(true); }
});
Test("Local DPAPI 선택 저장·검증·수정·손상·실패 시 원본 유지", () =>
{
    var temp = Directory.CreateTempSubdirectory("lab-profile-");
    try
    {
        using var account = new Accounts(temp.FullName, true);
        var profile = new ConnectionProfile(temp.FullName);
        var fake = new FakeSql();
        var lab = Lab(fake);
        var secret = Guid.NewGuid().ToString();
        var config = new SaveSettings { Settings=settings with { Auth="Sql",Login="sample",
            Encryption="Optional",TrustServerCertificate=true }, Password=secret };
        var request = new ConnectRequest { Input=config, Remember=true };
        void Connect(ConnectRequest r) => lab.ConnectAsync(r,profile,default).GetAwaiter().GetResult();
        Assert(!profile.Exists && fake.Opens == 0);
        Connect(new() { Input=config });
        Assert(!profile.Exists && fake.Opens == 2);
        Connect(request);
        var file = Path.Combine(temp.FullName,"connection.dat");
        var bytes = File.ReadAllBytes(file);
        Assert(profile.Exists && profile.Load().Password == secret && profile.Load().Settings == config.Settings);
        Assert(!System.Text.Encoding.UTF8.GetString(bytes).Contains(secret));
        lab.Disconnect();
        Assert(lab.IsMock && profile.Exists && fake.Opens == 4);
        Connect(new() { Saved=true });
        Assert(fake.Opens == 6 && !lab.IsMock);
        Denied(() => Connect(new() { Saved=true,Input=input }),"함께");
        fake.Offline = true;
        try { Connect(new() { Input=input,Remember=true }); throw new Exception(); }
        catch (InvalidOperationException) { }
        var failed = System.Text.Json.JsonSerializer.SerializeToElement(lab.Status()).GetProperty("settings");
        Assert(fake.Opens == 7 && failed.GetProperty("Encryption").GetString() == "Mandatory"
            && !failed.GetProperty("TrustServerCertificate").GetBoolean());
        Denied(() => Preview(lab),"스키마");
        fake.Offline = false;
        fake.Incomplete = true;
        Denied(() => Connect(new() { Input=input,Remember=true }),"9개");
        Denied(() => Preview(lab),"스키마");
        Assert(bytes.SequenceEqual(File.ReadAllBytes(file)));
        fake.Incomplete = false;
        Connect(new() { Input=input,Remember=true });
        Assert(profile.Load().Settings == settings && profile.Load().Password == null);
        lab.Disconnect();
        var count = fake.Opens;
        File.WriteAllText(file, "not encrypted");
        Denied(() => Connect(new() {Saved=true}),"다시 입력");
        Assert(fake.Opens == count && lab.IsMock);
        profile.Delete();
        Assert(!profile.Exists);
    }
    finally { temp.Delete(true); }
});
foreach (var encryption in new[] { "Optional", "Mandatory" })
foreach (var trust in new[] { false, true })
    Test($"SqlClient 암호화 {encryption} / 인증서 신뢰 {trust}", () =>
    {
        var config = settings with { Auth="Sql", Login="fixture", Encryption=encryption,
            TrustServerCertificate=trust, ConnectTimeout=19 };
        using var connection = ConnectionFactory.CreateConnection(config, Guid.NewGuid().ToString(), SqlCatalog.Database);
        var options = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert(options.Encrypt.Equals(encryption == "Optional" ? SqlConnectionEncryptOption.Optional
            : SqlConnectionEncryptOption.Mandatory) && options.TrustServerCertificate == trust);
        Assert(!options.Pooling && !options.PersistSecurityInfo && options.ConnectRetryCount == 0
            && options.InitialCatalog == "LocalDatabase" && options.ConnectTimeout == 19);
    });
Test("허용하지 않은 암호화 옵션 거부", () =>
{
    foreach (var invalid in new[] { "Strict", "optional", "True", "", null! })
        Denied(() => ConnectionFactory.CreateConnection(settings with { Encryption=invalid }, null, SqlCatalog.Database), "암호화");
});
Test("기존 DPAPI 프로필의 기본값 Mandatory / False", () =>
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    var temp = Directory.CreateTempSubdirectory("lab-legacy-");
    try
    {
        using var account = new Accounts(temp.FullName, true);
        var legacy = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
            Settings = new { settings.Mode, settings.Server, settings.Port, settings.Instance, settings.Auth,
                settings.Login, settings.ConnectTimeout, settings.CommandTimeout }, Password = (string?)null });
        File.WriteAllBytes(Path.Combine(temp.FullName,"connection.dat"),
            ProtectedData.Protect(legacy, null, DataProtectionScope.CurrentUser));
        var restored = new ConnectionProfile(temp.FullName).Load().Settings;
        Assert(restored == settings && restored.Encryption == "Mandatory" && !restored.TrustServerCertificate);
    }
    finally { temp.Delete(true); }
});
Test("Field006는 표시 전용이며 결과 비교와 판정에서 제외", () =>
{
    var fake = new FakeSql { EmployeeName="가상<em>직원</em>", Code="60", Department="001234", MainDepartment="009999" };
    var lab = Connected(fake);
    var first = Preview(lab);
    fake.EmployeeName = "가상 대체명";
    var second = Preview(lab);
    Assert(first.EmployeeName == "가상<em>직원</em>" && second.EmployeeName == fake.EmployeeName);
    Assert(first.Data.Matches(second.Data) && first.Status == second.Status && first.Planned == second.Planned);
    Assert(first.Data.People.Single().Field025 == "60" && first.Token == null && !first.CanSimulate);
    var json = System.Text.Json.JsonSerializer.Serialize(first);
    Assert(!json.Contains("do-not-return") && !json.Contains("PASSWORD") && !json.Contains("wrong"));
});
Test("Field006 누락·NULL·빈 문자열·공백이면 이름 없음", () =>
{
    foreach (var fake in new[] { new FakeSql { OmitName=true }, new FakeSql(),
        new FakeSql { EmployeeName="" }, new FakeSql { EmployeeName="   " } })
    {
        var result = Preview(Connected(fake));
        Assert(result.EmployeeName == null && result.Status == "partial" && result.Trace!.Runs.Length == 3);
    }
});
Test("char(6) 부서코드 공백은 목표 상태에서만 빈 값과 동일", () =>
{
    var fake = new FakeSql { FixedSchema=true, NoDays=true };
    var lab = Connected(fake);
    var original = Preview(lab);
    foreach (var hr in new[] { "", "      " })
    foreach (var account in new[] { "", "      " })
    {
        fake.Department = hr;
        fake.MainDepartment = account;
        var review = Preview(lab);
        Assert(review.Status == "completed" && review.Planned == new Counts(1,0,1));
        Assert(review.Data.People.Single().Field029 == hr && review.Data.Accounts.Single().Field093 == account);
        Assert(review.Data.Matches(original.Data) == (hr == "" && account == ""));
    }
    fake.Department = "001234";
    Assert(Preview(lab).Status == "partial");
    fake.Department = "      ";
    fake.MainDepartment = "000001";
    Assert(Preview(lab).Status == "partial");
});
Test("decimal(8,0) 퇴사일과 잔여 근태·다른 입력일 판정 유지", () =>
{
    var fake = new FakeSql { FixedSchema=true, Department="      ", MainDepartment="      " };
    var lab = Connected(fake);
    var result = Preview(lab);
    Assert(result.Status == "partial" && result.Data.Days.Single().Field050 == "20260401");
    Assert(result.Data.People.Single().Field026 == "20260331");
    var date = fake.Commands[5].Args[1];
    Assert(date.SqlDbType == System.Data.SqlDbType.Decimal && date.Precision == 8 && date.Scale == 0 &&
        (decimal)date.Value == 20260331m);
    Assert((string)fake.Commands[4].Args[0].Value == "0001009" && (string)fake.Commands[6].Args[0].Value == "M0001009");
    fake.NoDays = true;
    var other = lab.PreviewAsync(target with { RetireDate="2026-04-01" },default).GetAwaiter().GetResult();
    Assert(other.Status == "partial" && other.Planned.Days == 0);
    Assert(Preview(lab).Status == "completed");
});
Console.WriteLine($"{passed} tests passed");
ChangeTests.Run().GetAwaiter().GetResult();
HistoryTests.Run().GetAwaiter().GetResult();

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.Ticks;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class FaultyStore(IRetirementStore store, string fault) : IRetirementStore
{
    public T Transaction<T>(Func<IRetirementSession,T> work) =>
        store.Transaction(db => work(new Fault(db, fault)));

    private sealed class Fault(IRetirementSession db, string fault) : IRetirementSession
    {
        public Snapshot Read(Target t) => db.Read(t);
        public bool MatchesChanges(Target t, Snapshot approved) => db.MatchesChanges(t, approved);
        private int Check(string stage, int count) =>
            fault == stage ? throw new OperationError("강제 오류") : count;
        public int UpdateHr(Target t) => Check("hr", db.UpdateHr(t));
        public int DeleteAttendance(Target t)
        {
            if (fault == "wrongRows") return db.DeleteAttendance(t with { EmpNo = "9901003" });
            var count = db.DeleteAttendance(t);
            if (fault == "extra") db.DeleteAttendance(t with { EmpNo = "9901003" });
            return Check("days", count) + (fault == "count" ? 1 : 0);
        }
        public int DisableAccount(Target t) => Check("account", db.DisableAccount(t));
    }
}
