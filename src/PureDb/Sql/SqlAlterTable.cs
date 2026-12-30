namespace PureDb;

/// <summary>为原生表追加一列。</summary>
/// <param name="Table">现有表名。</param>
/// <param name="Column">新列的完整定义。</param>
internal sealed record AddColumn(string Table, SqlColumn Column) : SqlStatement;

/// <summary>重命名原生表或列。</summary>
/// <param name="Table">现有表名。</param>
/// <param name="Column">旧列名，空值表示重命名表。</param>
/// <param name="Name">新的对象名。</param>
internal sealed record RenameTableObject(string Table, string? Column, string Name) : SqlStatement;

/// <remarks>验证模式依赖，在同一个原子提交中暂存目录与行变更。</remarks>
internal sealed partial class SqlSession
{
    /// <summary>禁止对兼容文件、未解析的视图和触发器依赖执行模式迁移。</summary>
    /// <param name="name">待修改的表。</param>
    /// <returns>当前事务中可见的原生表。</returns>
    private SqlTable AlterTarget(string name)
    {
        if (snapshot is not Database.Snapshot)
            throw new NotSupportedException("ALTER TABLE requires native .dbx storage.");
        if (Catalog.Views.Count != 0 || Catalog.Triggers.Count != 0)
            throw new SqlException("ALTER TABLE requires a catalog without views or triggers");
        return Catalog.Table(name);
    }

    /// <summary>为新布局分配独立键空间，防止事务内把旧行按新列数解码。</summary>
    /// <param name="change">已解析的新列声明。</param>
    private void AppendColumn(AddColumn change)
    {
        var table = AlterTarget(change.Table);
        var column = change.Column;
        if (column.Name.Length == 0 || table.Columns.Any(c => c.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase)))
            throw new SqlException("Invalid or duplicate column name");
        if (Catalog.NextId >= 1 << 23)
            throw new SqlException("Table identifier space exhausted");
        var value = column.Default is null ? null : new SqlBinding().Bind(column.Default, SqlDatabase.EmptyParameters)([]);
        if (value is not null)
            value = Coerce(column, value);
        var rows = Data(table).Rows;
        if (column.NotNull && value is null && rows.Length != 0)
            throw new SqlException("Adding a NOT NULL column to a populated table requires a non-NULL default");

        ChangeCatalog(c =>
        {
            var replacement = c.Table(table.Name);
            replacement.Id = c.NextId++;
            replacement.Columns.Add(column);
        });
        var next = Catalog.Table(table.Name);
        int primary = table.Primary;
        foreach (var row in rows)
        {
            long id = (long)row[primary]!;
            var expanded = new object?[row.Length + 1];
            for (int i = 0; i < row.Length; i++)
                expanded[i] = SqlJsonFunctions.Unwrap(row[i]);
            expanded[^1] = value;
            Stage(Mutation.Delete(StorageId(table, id)));
            Stage(Mutation.Put(StorageId(next, id), next.Id, SqlCodec.Encode(expanded)));
        }
    }

    /// <summary>仅修改目录。无法可靠重绑定的列引用和外键在变更前报错。</summary>
    /// <param name="change">已解析的表或列重命名。</param>
    private void RenameObject(RenameTableObject change)
    {
        var table = AlterTarget(change.Table);
        string name = change.Name;
        if (string.IsNullOrEmpty(name) || name.Contains('.'))
            throw new SqlException("Invalid new name");
        if (table.Checks.Count > 0 || table.ForeignKeys.Count > 0 ||
            Catalog.Tables.Any(t => t.ForeignKeys.Any(f => f.Parent.Equals(table.Name, StringComparison.OrdinalIgnoreCase))) ||
            table.Indexes.Any(i => i.Expression is not null))
            throw new SqlException("RENAME does not support foreign keys, CHECK, expression or composite indexes");
        if (change.Column is null)
        {
            if (Catalog.Tables.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new SqlException("Table already exists");
            // 在新目录建立名称查找表之前修改对象名。
            ChangeCatalog(c => c.Tables.Single(t => t.Id == table.Id).Name = name);
            return;
        }
        int ordinal = table.Column(change.Column);
        if (table.Columns.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new SqlException("Duplicate column name");
        ChangeCatalog(c =>
        {
            var copy = c.Table(table.Name);
            copy.Columns[ordinal] = copy.Columns[ordinal] with
            {
                Name = name
            };
            for (int i = 0; i < copy.Indexes.Count; i++)
                if (copy.Indexes[i].Column.Equals(change.Column, StringComparison.OrdinalIgnoreCase))
                    copy.Indexes[i] = copy.Indexes[i] with
                    {
                        Column = name
                    };
        });
    }
}
