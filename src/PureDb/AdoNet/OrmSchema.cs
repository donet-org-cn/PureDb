namespace PureDb.AdoNet;

/// <summary>可由 ORM 映射生成的一列纯托管数据库模式。</summary>
/// <param name="Name">持久化列名。</param>
/// <param name="ClrType">进入 ADO.NET 参数的类型。</param>
/// <param name="Nullable">列是否允许空值。</param>
/// <param name="PrimaryKey">列是否为整数主键。</param>
/// <param name="Identity">是否由数据库分配主键。</param>
internal sealed record OrmColumn(string Name, Type ClrType, bool Nullable, bool PrimaryKey, bool Identity);

/// <summary>由 ORM 模型声明的普通列索引。</summary>
/// <param name="Name">数据库中的索引名称。</param>
/// <param name="Unique">是否拒绝重复索引键。</param>
/// <param name="Columns">依次参与索引的列和排序方向。</param>
internal sealed record OrmIndex(string Name, bool Unique, (string Column, bool Descending)[] Columns);

/// <summary>为可选 ORM 生成受支持的初始建表语句，并拒绝隐式改动已有表结构。</summary>
internal static class OrmSchema
{
    /// <summary>为不存在的实体表生成建表命令，已有表须匹配列、类型和主键。</summary>
    /// <param name="catalog">现有提交的数据库模式。</param>
    /// <param name="tableName">实体对应的表名。</param>
    /// <param name="columns">通过 ORM 映射取得的持久化列。</param>
    /// <param name="indexes">模型显式声明的普通索引。</param>
    /// <returns>应原子执行的模式命令，已有表匹配时返回空。</returns>
    internal static string? CreateTable(SqlCatalog catalog, string tableName, IReadOnlyList<OrmColumn> columns, IReadOnlyList<OrmIndex> indexes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        var primary = columns.Where(c => c.PrimaryKey).Select(c => c.Name).ToArray();
        if (primary.Length == 0 || columns.Any(c => c.Identity && (!c.PrimaryKey || primary.Length != 1)))
            throw new NotSupportedException($"PureDb requires a primary key in {tableName}. Only a single integer primary key can generate an identity.");
        if (columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
            throw new NotSupportedException($"The mapped columns of {tableName} must have distinct names.");

        var types = columns.Select(c => StoreType(c.ClrType)).ToArray();
        if (primary.Length == 1 && columns.Select((column, i) => column.PrimaryKey && types[i] != "INTEGER").Any(b => b))
            throw new NotSupportedException($"The primary key of {tableName} must be an integer.");
        var existing = catalog.Tables.FirstOrDefault(t => t.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!existing.PrimaryColumns().Select(i => existing.Columns[i].Name).SequenceEqual(primary, StringComparer.OrdinalIgnoreCase) ||
                existing.Columns.Count(c => !c.Hidden) != columns.Count || columns.Select((column, i) =>
                existing.Columns.Any(c => !c.Hidden && c.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase) && c.Type == types[i] &&
                    (c.NotNull || c.Primary) == (!column.Nullable || column.PrimaryKey))).Any(matches => !matches) ||
                indexes.Any(index => !existing.Indexes.Any(current => MatchesIndex(current, index))))
                throw new NotSupportedException($"The mapped model of {tableName} differs from the existing table. Migrate it explicitly.");
            return null;
        }

        var definitions = columns.Select((c, i) =>
            Quote(c.Name) + " " + types[i] + (c.PrimaryKey && primary.Length == 1 ? " PRIMARY KEY" : c.Nullable && !c.PrimaryKey ? "" : " NOT NULL"));
        if (primary.Length > 1)
            definitions = definitions.Append("PRIMARY KEY (" + string.Join(", ", primary.Select(Quote)) + ")");
        string table = Quote(tableName);
        var create = "CREATE TABLE " + table + " (" + string.Join(", ", definitions) + ");";
        var indexStatements = indexes.Select(i => "CREATE " + (i.Unique ? "UNIQUE " : "") + "INDEX " + Quote(i.Name) + " ON " + table +
            " (" + string.Join(", ", i.Columns.Select(c => Quote(c.Column) + (c.Descending ? " DESC" : ""))) + ");");
        return string.Join(Environment.NewLine, indexStatements.Prepend(create));
    }

    /// <summary>核对已持久化的列索引，区分唯一性、列顺序及排序方向。</summary>
    /// <param name="current">数据库内的索引。</param>
    /// <param name="expected">ORM 模型中的索引声明。</param>
    /// <returns>声明与持久化索引是否一致。</returns>
    private static bool MatchesIndex(SqlIndex current, OrmIndex expected)
    {
        if (!current.Name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase) || current.Unique != expected.Unique)
            return false;
        if (current.Expression is null)
            return expected.Columns.Length == 1 && !expected.Columns[0].Descending &&
                current.Column.Equals(expected.Columns[0].Column, StringComparison.OrdinalIgnoreCase);
        if (current.Expression.Op != "composite" || current.Expression.Args.Length != expected.Columns.Length)
            return false;
        for (int i = 0; i < expected.Columns.Length; i++)
        {
            var expression = current.Expression.Args[i];
            var column = expected.Columns[i];
            if (expression.Op != "column" || !column.Column.Equals(expression.Value as string, StringComparison.OrdinalIgnoreCase) ||
                column.Descending != (current.Descending?[i] ?? false))
                return false;
        }
        return true;
    }

    /// <summary>把受支持的 CLR 类型映射到 PureDb 原生存储类型。</summary>
    /// <param name="type">实体属性或显式映射的 CLR 类型。</param>
    /// <returns>数据库列的类型名称。</returns>
    private static string StoreType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsEnum)
            type = Enum.GetUnderlyingType(type);
        if (type == typeof(byte[]))
            return "BLOB";
        if (type == typeof(Guid) || type == typeof(DateTimeOffset))
            return "TEXT";
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean or TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or
                TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 => "INTEGER",
            TypeCode.Single or TypeCode.Double => "REAL",
            TypeCode.String or TypeCode.DateTime => "TEXT",
            _ => throw new NotSupportedException($"Map {type.Name} explicitly to an INTEGER, REAL, BLOB or TEXT property.")
        };
    }

    /// <summary>按 SQL 标识符规则引用模式名称。</summary>
    /// <param name="name">表名或列名。</param>
    /// <returns>可安全写入 DDL 的引用名称。</returns>
    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}
