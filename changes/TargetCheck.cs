using System.Data;

namespace OperationsLab.Changes;

// Only fixed labels and type metadata may reach the console. Never log row values or exception text.
internal sealed class TargetCheck
{
    private string stage="", method="", column="-", expectedSql="-", actualSql="-",
        expectedClr="-", actualClr="-", isNull="-";

    internal void Stage(string step, string operation)
    {
        stage=step;
        method=operation;
        column=expectedSql=actualSql=expectedClr=actualClr=isNull="-";
    }

    internal string Diagnostic(Exception ex) =>
        $"stage={stage} exception={ex.GetType().Name} method={method} column={column} " +
        $"SQL(expected/actual)={expectedSql}/{actualSql} CLR(expected/actual)={expectedClr}/{actualClr} DBNull={isNull}";

    private T Field<T>(IDataRecord row, int index, string name, string sql)
    {
        Stage(stage,"TargetCheck.Field");
        column=$"{name}[{index}]";
        expectedSql=sql;
        expectedClr=typeof(T).Name;
        if (index>=row.FieldCount) throw new InvalidDataException();
        var type=row.GetDataTypeName(index);
        actualSql=type is "nvarchar" or "varchar" or "char" or "nchar" or "bit" or "int" or "bigint"
            or "smallint" or "tinyint" or "uniqueidentifier" or "sql_variant" or "decimal" or "numeric"
            or "binary" or "varbinary" or "datetime" or "date" or "float" or "real" ? type : "other";
        var clr=row.GetFieldType(index);
        actualClr=clr.Namespace=="System" ? clr.Name : "other";
        bool missing=row.IsDBNull(index);
        isNull=missing.ToString();
        if (missing || row.GetName(index)!=name || type!=sql || clr!=typeof(T) ||
            row.GetValue(index) is not T value)
            throw new InvalidDataException();
        return value;
    }

    private string Text(IDataRecord row,int index,string name) => Field<string>(row,index,name,"nvarchar");
    private int Number(IDataRecord row,int index,string name) => Field<int>(row,index,name,"int");

    internal LabTarget.Facts Server(IDataRecord row)
    {
        Stage("server-fields","TargetCheck.Server");
        if (row.FieldCount>14) throw new InvalidDataException();
        return new(
            Text(row,0,"MachineName"),
            Text(row,1,"ServerName"),
            Text(row,2,"InstanceName"),
            Text(row,3,"Edition"),
            Text(row,4,"ProductVersion"),
            Text(row,5,"Transport"),
            Text(row,6,"Authentication"),
            Text(row,7,"DatabaseName"),
            Number(row,8,"DatabaseId"),
            Text(row,9,"LoginName"),
            Text(row,10,"UserName"),
            Number(row,11,"IsSysAdmin"),
            Number(row,12,"IsDbOwner"),
            Number(row,13,"HasControl"));
    }

    internal void Marker(IDataRecord row)
    {
        Stage("marker-fields","TargetCheck.Marker");
        if (row.FieldCount>5) throw new InvalidDataException();
        var marker=Field<Guid>(row,0,"Marker","uniqueidentifier");
        var host=Text(row,1,"HostName");
        var id=Number(row,2,"DatabaseId");
        var version=Number(row,3,"FixtureVersion");
        var ready=Field<bool>(row,4,"IsReady","bit");
        Stage("marker-policy","LabTarget.RequireMarker");
        LabTarget.RequireMarker(marker,host,id,version,ready);
    }
}
