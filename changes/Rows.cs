using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Retirement;

namespace OperationsLab.Changes;

internal sealed record Person(string Field001, string Field002, string? Field025, string? Field026, string? Field029);
internal sealed record DayKey(string Field049, string Field050, string Field051, string Field052);
internal sealed record Day(DayKey Key, [property: System.Text.Json.Serialization.JsonIgnore] string Fingerprint);
internal sealed record Rows(Person[] People, Day[] Days, Account[] Accounts)
{
    internal Counts Counts => new(People.Length, Days.Length, Accounts.Length);
    internal bool Matches(Rows other) => People.SequenceEqual(other.People) &&
        Accounts.SequenceEqual(other.Accounts) && Days.SequenceEqual(other.Days);

    internal static async Task<Rows> Read(ISqlSession db, Plan plan, ColumnInfo[] schema, int timeout, CancellationToken ct, Action<string?>? showName=null)
    {
        List<Person> people = [];
        List<Day> days = [];
        List<Account> accounts = [];
        for (int i = 0; i < 3; ++i)
        {
            using var cmd = plan.Command(i, false, schema, timeout);
            await using var reader = await db.ReadAsync(cmd, ct);
            if (i == 1)
            {
                var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
                if (!names.SequenceEqual(schema.Where(f => f.Table == "Attendance").Select(f => f.Column)))
                    throw new InvalidDataException();
            }
            string? Value(string name) => reader[name] is DBNull ? null :
                Convert.ToString(reader[name], CultureInfo.InvariantCulture);
            string Key(string name) => Value(name) ?? throw new InvalidDataException();
            while (await reader.ReadAsync(ct))
            {
                switch (i)
                {
                    case 0:
                        if (showName != null && Enumerable.Range(0,reader.FieldCount).Any(n=>reader.GetName(n)=="Field006")) showName(Value("Field006"));
                        people.Add(new(Key("Field001"), Key("Field002"), Value("Field025"), Value("Field026"), Value("Field029")));
                        break;
                    case 1:
                        days.Add(new(new(Key("Field049"), Key("Field050"), Key("Field051"), Key("Field052")), Hash(reader)));
                        break;
                    case 2:
                        accounts.Add(new(Key("Field085"), Value("Field093"), Value("Field092")));
                        break;
                }
            }
            if (await reader.NextResultAsync(ct)) throw new InvalidDataException();
        }
        // Preserve multiplicity. Sorting never chooses one of several records for the same date.
        return new(people.ToArray(), days.OrderBy(d => d.Key.Field049, StringComparer.Ordinal)
            .ThenBy(d => d.Key.Field050, StringComparer.Ordinal).ThenBy(d => d.Key.Field051, StringComparer.Ordinal)
            .ThenBy(d => d.Key.Field052, StringComparer.Ordinal).ThenBy(d => d.Fingerprint, StringComparer.Ordinal)
            .ToArray(), accounts.ToArray());
    }

    // BinaryWriter length-prefixes strings. Fixed width representations keep fractional time,
    // offset, decimal scale, floating-point bits and padding. Unsupported types fail closed.
    internal static string Hash(DbDataReader reader)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), true);
        writer.Write(reader.FieldCount);
        for (int i = 0; i < reader.FieldCount; ++i)
        {
            writer.Write(reader.GetName(i));
            writer.Write(reader.GetDataTypeName(i));
            var value = reader.GetValue(i);
            writer.Write(value.GetType().FullName!);
            switch (value)
            {
                case DBNull: break;
                case string v: writer.Write(v); break;
                case byte[] v: writer.Write(v.Length); writer.Write(v); break;
                case bool v: writer.Write(v); break;
                case byte v: writer.Write(v); break;
                case short v: writer.Write(v); break;
                case int v: writer.Write(v); break;
                case long v: writer.Write(v); break;
                case float v: writer.Write(v); break;
                case double v: writer.Write(v); break;
                case decimal v: writer.Write(v); break;
                case DateTime v: writer.Write(v.Ticks); writer.Write((int)v.Kind); break;
                case DateTimeOffset v: writer.Write(v.Ticks); writer.Write(v.Offset.Ticks); break;
                case TimeSpan v: writer.Write(v.Ticks); break;
                case Guid v: writer.Write(v.ToByteArray()); break;
                default: throw new InvalidDataException();
            }
        }
        writer.Flush();
        stream.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }
}
