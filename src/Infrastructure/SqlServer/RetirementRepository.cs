using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using OperationsLab.Retirement;

namespace OperationsLab.Infrastructure.SqlServer;

// The adapter has no write interface and never accepts command text from a request.
public sealed class RetirementRepository(SqlCatalog catalog)
{
    public async Task<Review> ReadAsync(ISqlSession session, ServerIdentity identity,
        ColumnInfo[] schema, int timeout, Target target, CancellationToken ct)
    {
        target.Validate(mock: false);
        var plan = catalog.LoadReadOnly(target);
        var runs = new List<QueryRun>();
        var people = new List<Hr>();
        string? employeeName = null;
        var days = new List<Attendance>();
        var accounts = new List<Account>();
        QueryTrace Trace() => new(identity.Server, identity.Database, runs.ToArray(), Checks.Warning(schema));

        foreach (var step in plan.Reads)
        {
            var timer = Stopwatch.StartNew();
            var parameters = new List<string>();
            try
            {
                using var command = new SqlCommand(step.Text) { CommandTimeout = timeout };
                foreach (var name in step.Parameters)
                {
                    var parameter = Parameters.Bind(name, step.Table, plan.Bindings, schema);
                    command.Parameters.Add(parameter);
                    parameters.Add(Parameters.Describe(parameter));
                }

                await using var reader = await session.ReadAsync(command, ct);
                var fields = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < reader.FieldCount; i++)
                    fields.TryAdd(reader.GetName(i), i); // Keep the first occurrence for duplicate names.
                string? Get(string column) => Value(reader, fields[column], column);
                int count = 0;
                while (await reader.ReadAsync(ct))
                {
                    switch (step.File)
                    {
                        case "SelectEmployee.sql":
                            people.Add(new(Get("Field002")!, Get("Field025"), Get("Field026"), Get("Field029")));
                            if (people.Count == 1 && fields.ContainsKey("Field006"))
                                employeeName = Get("Field006");
                            break;
                        case "SelectAttendance.sql":
                            days.Add(new(Get("Field052")!, Get("Field050")!));
                            break;
                        case "SelectAccount.sql":
                            accounts.Add(new(Get("Field085")!, Get("Field093"), Get("Field092")));
                            break;
                    }
                    count++;
                }
                runs.Add(new(step.File, parameters.ToArray(), count, timer.ElapsedMilliseconds, true));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                runs.Add(new(step.File, parameters.ToArray(), null, timer.ElapsedMilliseconds, false));
                return new(target, new([], [], [], null), "failed", SqlErrors.Explain(ex),
                    new(0,0,0), null, plan, Trace());
            }
        }
        var data = new Snapshot(people.ToArray(), days.ToArray(), accounts.ToArray(), null);
        return RetirementService.Describe(target, data, plan) with
        {
            Trace = Trace(),
            EmployeeName = people.Count == 1 && !string.IsNullOrWhiteSpace(employeeName) ? employeeName : null
        };
    }

    private static string? Value(DbDataReader reader, int index, string column)
    {
        if (reader.IsDBNull(index)) return null;
        return reader.GetValue(index) switch
        {
            DateTime d when column == "Field026" && d.TimeOfDay == TimeSpan.Zero =>
                d.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
            var value => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }
}
