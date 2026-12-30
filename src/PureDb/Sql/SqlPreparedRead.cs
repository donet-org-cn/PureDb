namespace PureDb;

/// <summary>绑定到一个已打开数据库的 SELECT，重复执行时跳过 SQL 文本查找和解析。</summary>
public sealed class SqlPreparedQuery
{
    private readonly SqlDatabase _owner;
    private readonly Select _select;
    private readonly Func<SqlDatabase.TransactionSession?>? _transaction;

    /// <summary>保存供后续执行共享的不可变查询结构。</summary>
    /// <param name="owner">创建查询的数据库。</param>
    /// <param name="select">预先解析的查询语法树。</param>
    /// <param name="transaction">可选的当前连接事务访问器。</param>
    internal SqlPreparedQuery(SqlDatabase owner, Select select, Func<SqlDatabase.TransactionSession?>? transaction)
    {
        _owner = owner;
        _select = select;
        _transaction = transaction;
    }

    /// <summary>按当前模式和参数执行查询，不缓存数据或参数值。</summary>
    /// <param name="parameters">本次执行的值参数。</param>
    /// <returns>物化后的结果集。</returns>
    public SqlResult Execute(IReadOnlyDictionary<string, object?>? parameters = null) => _owner.QueryPrepared(_select, parameters, _transaction?.Invoke());
}

/// <remarks>本部分提供可复用的 SQL 查询及直接访问原生整数主键的入口。</remarks>
public sealed partial class SqlDatabase
{
    /// <summary>解析一次 SELECT，返回可重复绑定参数的查询对象。</summary>
    /// <param name="sql">一条 SELECT 语句。</param>
    /// <returns>在本数据库生命周期内复用的查询。</returns>
    public SqlPreparedQuery PrepareQuery(string sql) => PrepareQuery(sql, null);

    /// <summary>解析 SELECT，并将查询绑定至可选的 ADO.NET 事务访问器。</summary>
    /// <param name="sql">一条 SELECT 语句。</param>
    /// <param name="transaction">提供执行时当前事务的访问器。</param>
    /// <returns>可重复绑定不同参数的查询。</returns>
    internal SqlPreparedQuery PrepareQuery(string sql, Func<TransactionSession?>? transaction)
    {
        var statements = Parse(sql);
        return statements.Count == 1 && statements[0] is Select select
            ? new(this, select, transaction)
            : throw new SqlException("PrepareQuery requires one SELECT");
    }

    /// <summary>直接根据当前模式读取一张原生表的整数主键，无需生成或解析 SQL。</summary>
    /// <param name="table">需要读取的表。</param>
    /// <param name="id">要查找的整数主键。</param>
    /// <param name="columns">按返回顺序指定列，省略时读取可见列。</param>
    /// <returns>零行或一行，列名和 BLOB 值独立于数据库缓存。</returns>
    public SqlResult ReadPrimaryKey(string table, long id, params string[] columns) => ReadPrimaryKey(table, id, columns, null);

    /// <summary>在调用方的活动事务或提交快照中直接读取主键。</summary>
    /// <param name="table">当前模式中的表名。</param>
    /// <param name="id">要查找的整数主键。</param>
    /// <param name="columns">要投影的列。</param>
    /// <param name="transaction">活动的 ADO.NET 事务，可省略。</param>
    /// <returns>事务可见的主键行或空结果。</returns>
    internal SqlResult ReadPrimaryKey(string table, long id, string[] columns, TransactionSession? transaction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(columns);
        transaction ??= Volatile.Read(ref _sqlTransaction);
        if (transaction is not null)
            return transaction.ReadPrimaryKey(table, id, columns);
        if (_storage is Database database)
            return database.Read(static (snapshot, state) => new SqlSession(state.Owner, snapshot).ReadPrimaryKey(state.Table, state.Id, state.Columns),
                (Owner: this, Table: table, Id: id, Columns: columns));
        return ReadStoredPrimaryKey(table, id, columns);
    }

    /// <summary>在使用可替换的文件后端时读取原生主键投影。</summary>
    /// <param name="table">当前模式中的表名。</param>
    /// <param name="id">要读取的整数主键。</param>
    /// <param name="columns">要返回的列。</param>
    /// <returns>由当前后端快照提供的记录或空结果。</returns>
    private SqlResult ReadStoredPrimaryKey(string table, long id, string[] columns) =>
        _storage.Read(snapshot => new SqlSession(this, snapshot).ReadPrimaryKey(table, id, columns));
}

/// <remarks>本部分复用当前会话的主键索引和行投影。</remarks>
internal sealed partial class SqlSession
{
    /// <summary>跳过 SQL 语法树，按当前表的主键定位并解码指定投影。</summary>
    /// <param name="name">目标表名。</param>
    /// <param name="id">要查找的整数主键。</param>
    /// <param name="columns">目标列名，省略时投影全部可见列。</param>
    /// <returns>按列顺序返回零条或一条记录。</returns>
    internal SqlResult ReadPrimaryKey(string name, long id, string[] columns)
    {
        var table = Catalog.Table(name);
        if (table.HasCompositePrimary)
            throw new SqlException("ReadPrimaryKey requires a single INTEGER PRIMARY KEY. Query all composite key columns using SQL.");
        int count = columns.Length;
        if (count == 0)
            foreach (var column in table.Columns)
                if (!column.Hidden)
                    count++;
        Span<int> ordinals = count <= 32 ? stackalloc int[count] : new int[count];
        if (columns.Length == 0)
        {
            int at = 0;
            for (int i = 0; i < table.Columns.Count; i++)
                if (!table.Columns[i].Hidden)
                    ordinals[at++] = i;
        }
        else
            for (int i = 0; i < columns.Length; i++)
                ordinals[i] = table.Column(columns[i]);

        var names = new string[count];
        int primary = table.Primary;
        bool covering = true;
        for (int i = 0; i < ordinals.Length; i++)
        {
            int ordinal = ordinals[i];
            names[i] = table.Columns[ordinal].Name;
            covering &= ordinal == primary;
        }
        var row = id is >= 0 and < (1L << 40) ? ProjectRow(table, id, ordinals, covering) : null;
        return new(names, row is null ? [] : [row], "DirectPrimaryKeySeek");
    }
}
