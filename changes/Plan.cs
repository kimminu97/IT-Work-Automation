using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using OperationsLab.Infrastructure.SqlServer;
using OperationsLab.Retirement;

namespace OperationsLab.Changes;

// SqlCatalog checks the six original files, roles, parameters and order before this second pin.
internal sealed class Plan
{
    internal const string Module = "IT.Retirement";
    internal const string Version = "844F4C96EA17A4B793160AE991667B1BDE09C6FDD3480F16E29225E141509DE6";
    internal const string Meter = "\nSELECT ROWCOUNT_BIG() AS LabAffected, XACT_STATE() AS LabState, @@TRANCOUNT AS LabDepth;";
    private const string MetadataHash = "9E9963C7BCE3ED88FE0BF3B1544BF260635A236E8EB5E9359A3289B663518EC3";
    private readonly SqlPlan sql;
    internal readonly string Metadata;
    private readonly string identityText;
    internal Bindings Values => sql.Bindings;
    internal string SourceHash => sql.Version;

    internal Plan(string root, Target target)
    {
        target.Validate(mock: false);
        sql = new SqlCatalog(Path.Combine(root, "Retirement", "Sql")).LoadReadOnly(target);
        var bytes = File.ReadAllBytes(Path.Combine(root, "WriteSchema.sql"));
        var meta = Convert.ToHexString(SHA256.HashData(bytes));
        if (meta != MetadataHash) throw new InvalidDataException();
        Metadata = Encoding.UTF8.GetString(bytes);
        var identity = File.ReadAllBytes(Path.Combine(root, "Infrastructure", "SqlServer", "Identity.sql"));
        identityText = Encoding.UTF8.GetString(identity);
        var manifest = $"{Module}|MSSQL.Write.v1|{sql.Database}|Serializable\n{sql.Version}\n" +
            $"{Convert.ToHexString(SHA256.HashData(identity))}\n{meta}\n" +
            string.Join('|', sql.Writes.Select(w => w.File)) + Meter;
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest))) != Version)
            throw new InvalidDataException();
    }

    internal SqlPlan Display(string environment) => sql with { Environment=environment, Version=Version,
        Reads=sql.Reads.Select(x=>x with { Parameters=x.Parameters.ToArray() }).ToArray(),
        Writes=sql.Writes.Select(x=>x with { Parameters=x.Parameters.ToArray() }).ToArray() };

    internal WritePreview DescribeWrites(Field[] fields, int timeout)
    {
        var schema=fields.Select(f=>f.Info).ToArray();
        var commands=sql.Writes.Select((step,i)=>
        {
            using var cmd=Command(i,true,schema,timeout);
            return new WriteCommand(step.File, step.Text, step.Hash, cmd.Parameters.Cast<SqlParameter>().Select(Parameters.Describe).ToArray());
        }).ToArray();
        return new(Meter, commands);
    }

    internal object Evidence(Field[] fields, int timeout)
    {
        var preview = DescribeWrites(fields, timeout);
        return new { Version, SourceHash, Values, preview.Meter, preview.Commands, Reads=sql.Reads };
    }

    internal bool Permits(string text, int? nextWrite) =>
        text == identityText || text == Metadata || sql.Reads.Any(r => r.Text == text) ||
        (nextWrite is >= 0 and < 3 && text == sql.Writes[nextWrite.Value].Text + Meter);

    internal SqlCommand Command(int index, bool change, ColumnInfo[] schema, int timeout)
    {
        var step = (change ? sql.Writes : sql.Reads)[index];
        var command = new SqlCommand(change ? step.Text + Meter : step.Text) { CommandTimeout = timeout };
        try
        {
            foreach (var name in step.Parameters)
                command.Parameters.Add(Parameters.Bind(name, step.Table, Values, schema));
            return command;
        }
        catch { command.Dispose(); throw; }
    }
}

internal sealed record WritePreview(string Meter, WriteCommand[] Commands);
internal sealed record WriteCommand(string File, string Text, string Hash, string[] Parameters);

internal sealed record Field(string Table, string Column, string Type, int Length, int Precision,
    int Scale, bool Nullable, int Key, bool Computed, bool Masked)
{
    internal ColumnInfo Info => new(Table, Column, Type, Length, Precision, Scale, null, Nullable);
}

internal static class WriteSchema
{
    private static readonly (string Table, string Name, string Type, int Width, int Key)[] Required = [
        ("Personnel","Field001","char",1,1), ("Personnel","Field002","char",7,2),
        ("Personnel","Field025","char",2,0), ("Personnel","Field026","decimal",8,0),
        ("Personnel","Field029","char",6,0), ("Attendance","Field049","char",1,1),
        ("Attendance","Field050","decimal",8,2), ("Attendance","Field051","char",6,3),
        ("Attendance","Field052","char",7,4), ("Accounts","Field085","varchar",20,1),
        ("Accounts","Field093","char",6,0), ("Accounts","Field092","char",1,0)
    ];

    internal static async Task<Field[]> Check(ISqlSession db, Plan plan, int timeout, CancellationToken ct)
    {
        using var cmd = new SqlCommand(plan.Metadata) { CommandTimeout = timeout };
        await using var reader = await db.ReadAsync(cmd, ct);
        List<Field> fields = [];
        int Number(int i) => Convert.ToInt32(reader.GetValue(i));
        while (await reader.ReadAsync(ct))
            fields.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), Number(3),
                Number(4), Number(5), reader.GetBoolean(6), Number(7), reader.GetBoolean(8), reader.GetBoolean(9)));
        if (fields.Any(f => f.Masked) || fields.Count(f => f.Key != 0) != 7 ||
            fields.DistinctBy(f => (f.Table, f.Column)).Count() != fields.Count) throw new InvalidDataException();
        foreach (var (table, name, type, width, key) in Required)
        {
            var f = fields.SingleOrDefault(x => x.Table == table && x.Column == name);
            if (f == null || f.Nullable || f.Computed || f.Key != key || f.Type != type ||
                (type == "decimal" ? f.Precision != width || f.Scale != 0 : f.Length != width))
                throw new InvalidDataException();
        }
        return fields.ToArray();
    }
}
