using OperationsLab.Retirement;

namespace OperationsLab.Mock;

public sealed record Scenario(string EmpNo, string Label, string Name, string Store, string Department);

public sealed class MockStore : IRetirementStore
{
    public static readonly Scenario[] Scenarios = [
        new("9901001", "정상 처리", "김하늘", "강남점", "D102"),
        new("9901002", "삭제 대상 없음", "박은별", "홍대점", "D103"),
        new("9901003", "계정 없음", "이바다", "신촌점", "D104"),
        new("9901004", "이미 퇴사", "최가람", "용산점", "D105"),
        new("9901005", "인사정보 중복", "한나래", "건대점", "D106"),
        new("9901006", "계정 중복", "정여름", "잠실점", "D107"),
        new("9901007", "일부 처리", "오새봄", "명동점", "D108"),
        new("9901008", "중간 실패 · 롤백", "윤가온", "대전점", "D109"),
        new("0001009", "대량 근태기록", "임겨울", "수원점", "D110"),
        new("9999999", "미등록 사원", "", "", "")
    ];

    private readonly object gate = new();
    private Rows rows = Seed();

    public void Reset()
    {
        lock (gate) rows = Seed();
    }

    public T Transaction<T>(Func<IRetirementSession, T> work)
    {
        lock (gate)
        {
            var draft = new Rows([.. rows.People], [.. rows.Days], [.. rows.Accounts]) { Original = rows };
            var result = work(draft);
            rows = draft with { Original = null };
            return result;
        }
    }

    private static Rows Seed()
    {
        Rows data = new([], [], []);
        foreach (var item in Scenarios.Where(s => s.Name.Length > 0))
        {
            string id = item.EmpNo;
            var person = id == "9901004" ? new Hr(id, "71", "20260331", "") : new Hr(id, "01", "", item.Department);
            var account = id is "9901004" or "9901007"
                ? new Account("M" + id, "", "N") : new Account("M" + id, item.Department, "Y");
            data.People.Add(person);
            if (id == "9901005") data.People.Add(person);
            if (id != "9901003") data.Accounts.Add(account);
            if (id == "9901006") data.Accounts.Add(account);
            int last = id switch { "9901002" or "9901004" => 0, "0001009" => 80, _ => 5 };
            for (int i = -1; i <= last; i++)
                data.Days.Add(new(id, new DateOnly(2026, 3, 31).AddDays(i).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)));
        }
        return data;
    }

    private sealed record Rows(List<Hr> People, List<Attendance> Days, List<Account> Accounts) : IRetirementSession
    {
        public Rows? Original { get; init; }

        // Check the complete draft, including other employees and protected days.
        public bool MatchesChanges(Target target, Snapshot approved)
        {
            if (Original is null) return false;
            var expectedHr = new Hr(target.EmpNo, "71", target.SqlDate(), "");
            var expectedAccount = new Account(target.UserId(), "", "N");
            return People.SequenceEqual(Original.People.Select(p => p == approved.People.Single() ? expectedHr : p))
                && Accounts.SequenceEqual(Original.Accounts.Select(a => a == approved.Accounts.Single() ? expectedAccount : a))
                && Days.SequenceEqual(Original.Days.Where(day => !approved.Days.Contains(day)));
        }

        private static bool IsAfter(Attendance row, Target t) =>
            row.Field052 == t.EmpNo && string.CompareOrdinal(row.Field050, t.SqlDate()) > 0;

        public Snapshot Read(Target target)
        {
            var item = Scenarios.SingleOrDefault(s => s.EmpNo == target.EmpNo && s.Name.Length > 0);
            return new(
                People.Where(p => p.Field002 == target.EmpNo).ToArray(),
                Days.Where(d => IsAfter(d, target)).OrderByDescending(d => d.Field050, StringComparer.Ordinal).ToArray(),
                Accounts.Where(a => a.Field085 == target.UserId()).ToArray(),
                item == null ? null : new(item.Name, item.Store));
        }

        public int UpdateHr(Target target)
        {
            int count = 0;
            for (int i = 0; i < People.Count; i++)
            {
                if (People[i].Field002 != target.EmpNo) continue;
                People[i] = People[i] with { Field025 = "71", Field026 = target.SqlDate(), Field029 = "" };
                count++;
            }
            return count;
        }

        public int DeleteAttendance(Target target) => Days.RemoveAll(d => IsAfter(d, target));

        public int DisableAccount(Target target)
        {
            if (target.EmpNo == "9901008")
                throw new OperationError("계정 변경 단계에서 모의 오류가 발생해 전체 롤백했습니다. 다시 조회하여 원본을 확인하세요.");
            int count = 0;
            for (int i = 0; i < Accounts.Count; i++)
            {
                if (Accounts[i].Field085 != target.UserId()) continue;
                Accounts[i] = Accounts[i] with { Field093 = "", Field092 = "N" };
                count++;
            }
            return count;
        }
    }
}
