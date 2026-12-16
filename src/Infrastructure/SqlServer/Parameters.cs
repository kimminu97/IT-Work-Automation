using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using OperationsLab.Retirement;

namespace OperationsLab.Infrastructure.SqlServer;

public static class Parameters
{
    public static SqlParameter Bind(string name, string table, Bindings values, ColumnInfo[] schema)
    {
        var (column, value) = name switch
        {
            "@EmpNo" => (table == "dbo.Personnel" ? "Field002" : "Field052", values.EmpNo),
            "@UserId" => ("Field085", values.UserId),
            "@RetireDate" when table == "dbo.Personnel" => ("Field026", values.RetireDate),
            "@RetireDate" when table == "dbo.Attendance" => ("Field050", values.RetireDate),
            _ => throw new OperationError("등록되지 않은 파라미터입니다.")
        };
        var meta = schema.Single(c => "dbo." + c.Table == table && c.Column == column);
        var type = meta.Type.ToLowerInvariant() switch
        {
            "char" => SqlDbType.Char, "varchar" => SqlDbType.VarChar,
            "nchar" => SqlDbType.NChar, "nvarchar" => SqlDbType.NVarChar,
            "tinyint" => SqlDbType.TinyInt, "smallint" => SqlDbType.SmallInt,
            "int" => SqlDbType.Int, "bigint" => SqlDbType.BigInt,
            "numeric" or "decimal" when meta.Scale == 0 => SqlDbType.Decimal,
            "date" when name == "@RetireDate" => SqlDbType.Date,
            "datetime" when name == "@RetireDate" => SqlDbType.DateTime,
            "datetime2" when name == "@RetireDate" => SqlDbType.DateTime2,
            "smalldatetime" when name == "@RetireDate" => SqlDbType.SmallDateTime,
            _ => throw new OperationError($"{column} 자료형에 대한 바인딩 검토가 필요합니다.")
        };
        if (name is "@EmpNo" or "@UserId" &&
            type is SqlDbType.Char or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.NVarChar)
            return BindLookup(name, value, type, meta.Length);

        var parameter = new SqlParameter(name, type);
        if (type is SqlDbType.Char or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.NVarChar)
        {
            if (meta.Length == null || meta.Length != -1 && value.Length > meta.Length)
                throw new OperationError($"{column} 길이를 확인하세요. 값을 잘라서 조회하지 않습니다.");
            parameter.Size = meta.Length.Value;
            parameter.Value = value;
        }
        else if (type is SqlDbType.Date or SqlDbType.DateTime or SqlDbType.DateTime2 or SqlDbType.SmallDateTime)
        {
            parameter.Value = DateTime.ParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture);
            if (type == SqlDbType.DateTime2) parameter.Scale = checked((byte)meta.TimePrecision!.Value);
        }
        else
        {
            if (value.Length > 1 && value[0] == '0' || !decimal.TryParse(value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var number) || value.Length > meta.Precision)
                throw new OperationError($"{column} 숫자형 변환 시 원래 값을 보존할 수 없습니다.");
            if (type == SqlDbType.Decimal) parameter.Precision = checked((byte)meta.Precision!.Value);
            try
            {
                parameter.Value = type switch
                {
                    SqlDbType.TinyInt => (object)(byte)number, SqlDbType.SmallInt => (short)number,
                    SqlDbType.Int => (int)number, SqlDbType.BigInt => (long)number, _ => number
                };
            }
            catch (OverflowException) { throw new OperationError($"{column}의 숫자 범위를 확인하세요."); }
        }
        return parameter;
    }

    private static SqlParameter BindLookup(string name, string value, SqlDbType type, int? length)
    {
        if (length is null or 0 or < -1 || string.IsNullOrWhiteSpace(value))
            throw new OperationError($"{name} 입력값과 컬럼 길이를 확인하세요.");

        bool unicode = type is SqlDbType.NChar or SqlDbType.NVarChar;
        // VARCHAR uses the server code page. Without it we cannot guarantee a lossless conversion.
        if (!unicode && !System.Text.Ascii.IsValid(value))
            throw new OperationError($"{name}의 비ASCII 문자를 보존할 수 있는지 VARCHAR 코드 페이지 확인이 필요합니다.");

        int minimum = name == "@UserId" ? 33 : 32;
        int size = Math.Max(minimum, Math.Max(length.Value, value.Length));
        if (length == -1 || size > (unicode ? 4000 : 8000)) size = -1;
        if (size != -1 && size < value.Length)
            throw new OperationError($"{name} 입력값을 자르지 않고 전달할 수 없습니다.");
        return new SqlParameter(name, unicode ? SqlDbType.NVarChar : SqlDbType.VarChar, size) { Value = value };
    }

    public static string Describe(SqlParameter p)
    {
        var type = p.SqlDbType.ToString();
        if (p.SqlDbType is SqlDbType.Char or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.NVarChar)
            type += $"({(p.Size == -1 ? "max" : p.Size)})";
        if (p.SqlDbType == SqlDbType.Decimal) type += $"({p.Precision},{p.Scale})";
        if (p.SqlDbType == SqlDbType.DateTime2) type += $"({p.Scale})";
        var value = p.Value is DateTime date ? date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : p.Value;
        return $"{p.ParameterName} = {value} ({type})";
    }
}
