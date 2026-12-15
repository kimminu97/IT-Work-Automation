using OperationsLab.Retirement;
using OperationsLab.Mock;

var store = new MockStore();
var clock = new TestClock();
var service = new RetirementService(store, clock);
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
Execution Request(Review review) => new(review.Target, review.Token!.Value, true);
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
    ("9901006","review","계정이 2건"), ("9901007","review","일부만 처리") })
{
    Test(reason, () =>
    {
        var plan = service.Preview(normal with { EmpNo = id });
        Assert(plan.Status == status && plan.Message.Contains(reason) && plan.Token is null);
        Assert(plan.Planned == new Counts(0,0,0));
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
    Assert(again.Status == "completed" && again.Token == null);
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
    var faulty = new RetirementService(new FaultyStore(store),clock);
    var before = All();
    Denied(() => faulty.Execute(Request(faulty.Preview(normal))), "전체 롤백");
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
    Assert(plan.Target.UserId == "M0001009" && plan.Target.SqlDate == "20260331");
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
Console.WriteLine($"{passed} tests passed");

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class FaultyStore(IRetirementStore store) : IRetirementStore
{
    public T Transaction<T>(Func<IRetirementSession,T> work) =>
        store.Transaction(db => work(new WrongCount(db)));

    private sealed class WrongCount(IRetirementSession db) : IRetirementSession
    {
        public Snapshot Read(Target t) => db.Read(t);
        public int UpdateHr(Target t) => db.UpdateHr(t);
        public int DeleteAttendance(Target t) => db.DeleteAttendance(t) + 1;
        public int DisableAccount(Target t) => db.DisableAccount(t);
    }
}
