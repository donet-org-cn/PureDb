namespace PureDb;

/// <summary>ADO.NET 批处理的结果集以及直接受影响行数。</summary>
/// <param name="Results">按语句顺序返回的结果集。</param>
/// <param name="Affected">写入影响行数，只读命令为负一。</param>
internal readonly record struct SqlReaderResult(IReadOnlyList<SqlResult> Results, int Affected);

/// <summary>收集一条顶层增删改的返回值，不包含触发器或级联的附带写入。</summary>
/// <param name="columns">返回列，非列值用负序号标记。</param>
internal sealed class SqlWriteOutput((string Name, int Ordinal, object? Constant)[] columns)
{
    private List<object?[]>? _rows;

    /// <summary>本语句成功插入的最后一个主键，更新与删除不会设置此值。</summary>
    internal long? LastInsertId
    {
        get; private set;
    }

    /// <summary>取走最新主键，防止后续不插入的语句重复使用旧值。</summary>
    /// <returns>上次取出后记录的主键，或空值。</returns>
    internal long? TakeLastInsertId()
    {
        long? value = LastInsertId;
        LastInsertId = null;
        return value;
    }

    /// <summary>是否需要读取每行的数据，常量结果可直接按实际影响行数生成。</summary>
    internal bool NeedsRow { get; } = Array.Exists(columns, c => c.Ordinal >= 0);

    /// <summary>记录成功插入的主键及需要返回的值。</summary>
    /// <param name="table">写入的表模式。</param>
    /// <param name="row">经过引擎类型规范化的行。</param>
    internal void Insert(SqlTable table, object?[] row)
    {
        LastInsertId = table.HasCompositePrimary ? null : (long)row[table.Primary]!;
        Add(row);
    }

    /// <summary>复制需要返回的列，确保结果中的可变值不会修改引擎数据。</summary>
    /// <param name="row">写入后或删除前的行。</param>
    internal void Add(object?[] row)
    {
        if (NeedsRow)
            (_rows ??= []).Add(Project(row));
    }

    /// <summary>按投影顺序物化一个独立的返回行。</summary>
    /// <param name="row">原始行，常量投影可传空数组。</param>
    /// <returns>独立的返回行值。</returns>
    private object?[] Project(object?[] row)
    {
        var result = new object?[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            var value = columns[i].Ordinal < 0 ? columns[i].Constant : row[columns[i].Ordinal];
            result[i] = value is byte[] bytes ? bytes.ToArray() : SqlJsonFunctions.Unwrap(value);
        }
        return result;
    }

    /// <summary>完成结果集，常量投影可以保留主键专用写入路径。</summary>
    /// <param name="table">投影使用的数据表模式。</param>
    /// <param name="affected">当前语句实际影响的行数。</param>
    /// <returns>对应 RETURNING 的结果集。</returns>
    internal SqlResult Result(SqlTable table, int affected)
    {
        IReadOnlyList<object?[]> rows = _rows is null ? [] : _rows;
        if (!NeedsRow && affected > 0)
        {
            var values = new object?[affected][];
            for (int i = 0; i < values.Length; i++)
                values[i] = Project([]);
            rows = values;
        }
        return new(columns.Select(c => c.Name).ToArray(), rows, "Returning")
        {
            FieldTypes = columns.Select(c => c.Ordinal >= 0 ? SqlSession.ColumnResultType(table.Columns[c.Ordinal]) : c.Constant?.GetType() ?? typeof(object)).ToArray()
        };
    }
}

/// <remarks>本部分构造增删改的返回结果，复用原有事务与约束逻辑。</remarks>
internal sealed partial class SqlSession
{
    /// <summary>绑定返回列并执行一次增删改，返回实际写入的行及新主键。</summary>
    /// <param name="returning">带返回列的增删改节点。</param>
    /// <param name="parameters">本次命令的参数。</param>
    /// <returns>返回行、受影响行数和本语句最后插入的主键。</returns>
    internal (SqlResult Result, int Affected, long? LastInsertId) ExecuteReturning(SqlReturning returning, IReadOnlyDictionary<string, object?> parameters)
    {
        var statement = returning.Statement is SqlWithStatement with ? with.Statement : returning.Statement;
        string name = statement switch
        {
            Insert insert => insert.Table,
            Update update => update.Table,
            Delete delete => delete.Table,
            _ => throw new SqlException("RETURNING requires INSERT, UPDATE or DELETE")
        };
        var table = Catalog.Table(name);
        var columns = new List<(string Name, int Ordinal, object? Constant)>();
        var binding = new SqlBinding(owner, this);
        binding.Add(table, name);
        foreach (var projection in returning.Projections)
        {
            var expression = projection.Expr;
            if (expression.Op == "star")
            {
                if (projection.Alias is not null || expression.Value is string qualifier && !name.Equals(qualifier, StringComparison.OrdinalIgnoreCase))
                    throw new SqlException("Invalid RETURNING wildcard");
                for (int i = 0; i < table.Columns.Count; i++)
                    if (!table.Columns[i].Hidden)
                        columns.Add((table.Columns[i].Name, i, null));
            }
            else if (expression.Op == "column")
            {
                int ordinal = binding.FindColumn((string)expression.Value!);
                if (ordinal < 0)
                    throw new SqlException($"Unknown RETURNING column: {expression.Value}");
                columns.Add((projection.Alias ?? table.Columns[ordinal].Name, ordinal, null));
            }
            else if (expression.Op is "literal" or "parameter")
            {
                var value = expression.Op == "literal" ? expression.Value : SqlPrimaryPlan.Parameter(expression, parameters);
                string label = Convert.ToString(expression.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
                columns.Add((projection.Alias ?? label, -1, value));
            }
            else
                throw new SqlException("RETURNING supports columns, literals and parameters");
        }

        var output = new SqlWriteOutput(columns.ToArray());
        int affected = Execute(returning.Statement, parameters, statement is Insert || output.NeedsRow ? output : null);
        return (output.Result(table, affected), affected, output.LastInsertId);
    }
}

/// <remarks>本部分让 ADO.NET 读取器可原子执行带返回行的写入批次。</remarks>
public sealed partial class SqlDatabase
{
    /// <summary>从同一快照读取，或提交一个包含写入结果的批次。</summary>
    /// <param name="text">ADO.NET 命令文本。</param>
    /// <param name="parameters">命令参数。</param>
    /// <param name="transaction">调用方当前的显式事务。</param>
    /// <param name="schemaOnly">是否禁止执行任何写入。</param>
    /// <param name="token">准入前及只读命令的取消信号。</param>
    /// <returns>物化结果和受影响行数。</returns>
    internal ValueTask<SqlReaderResult> ReadCommandAsync(string text, IReadOnlyDictionary<string, object?> parameters,
        TransactionSession? transaction, bool schemaOnly, CancellationToken token)
    {
        var statements = Parse(text);
        transaction ??= Volatile.Read(ref _sqlTransaction);
        if (statements.TrueForAll(s => s is Select))
        {
            var results = transaction is null ? QueryResults(statements, parameters) : transaction.Query(statements, parameters);
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new SqlReaderResult(results, -1));
        }
        if (schemaOnly)
            throw new NotSupportedException("SchemaOnly cannot execute DDL or DML");
        if (transaction is not null)
            return ValueTask.FromResult(transaction.ReadWriteResults(statements, parameters));

        return CommitReaderBatchAsync(statements, parameters, token);
    }

    /// <summary>提交读取器的写入批次，刷盘成功后才交付返回行。</summary>
    /// <param name="statements">已经解析的读写语句。</param>
    /// <param name="parameters">需要冻结的命令参数。</param>
    /// <param name="token">写入准入前的取消信号。</param>
    /// <returns>已提交批次的结果行和影响数量。</returns>
    private async ValueTask<SqlReaderResult> CommitReaderBatchAsync(List<SqlStatement> statements,
        IReadOnlyDictionary<string, object?> parameters, CancellationToken token)
    {
        var stable = SnapshotParameters(parameters, static value => value is byte[] bytes ? bytes.ToArray() : value);
        SqlReaderResult result = default;
        await _storage.TransformAsync(snapshot =>
        {
            var session = new SqlSession(this, snapshot);
            result = ReadWriteResults(session, statements, stable);
            session.ValidateForeignKeys(true);
            return (session.Mutations.Values.ToArray(), result.Affected);
        }, token).ConfigureAwait(false);
        return result;
    }

    /// <summary>执行一个原子读取器批次，跟踪同批次中最近的直接写入。</summary>
    /// <param name="session">执行批次的会话。</param>
    /// <param name="statements">已经解析的语句。</param>
    /// <param name="parameters">批次参数。</param>
    /// <returns>读取器结果和直接受影响行数。</returns>
    private SqlReaderResult ReadWriteResults(SqlSession session, List<SqlStatement> statements, IReadOnlyDictionary<string, object?> parameters)
    {
        var results = new List<SqlResult>();
        SqlWriteOutput? identity = null;
        long? lastId = null;
        int affected = 0, changes = 0;
        foreach (var statement in statements)
        {
            switch (statement)
            {
                case Select select:
                    var projection = ScalarWriteInfo(select);
                    results.Add(projection?.Expr.Op switch
                    {
                        "LAST_INSERT_ROWID" => WriteInfoResult(projection, lastId ?? 0),
                        "CHANGES" => WriteInfoResult(projection, changes),
                        _ => QueryResult(session, select, parameters)
                    });
                    break;
                case SqlReturning returning:
                    var result = session.ExecuteReturning(returning, parameters);
                    results.Add(result.Result);
                    affected += changes = result.Affected;
                    lastId = result.LastInsertId ?? lastId;
                    break;
                case SqlTransactionControl:
                    throw new SqlException("Use BeginTransaction for a reader batch with writes");
                default:
                    var operation = statement is SqlWithStatement with ? with.Statement : statement;
                    var output = operation is Insert ? identity ??= new SqlWriteOutput([]) : null;
                    int count = session.Execute(statement, parameters, output);
                    affected += count;
                    if (operation is Insert or Update or Delete)
                        changes = count;
                    lastId = output?.TakeLastInsertId() ?? lastId;
                    break;
            }
        }
        if (results.Count == 0)
            results.Add(new([], [], "Write"));
        return new(results, affected);
    }

    /// <summary>识别 ORM 追加在写入后的单列标量读取，不把它当作常规表表达式。</summary>
    /// <param name="select">待识别的 SELECT 节点。</param>
    /// <returns>零参数返回值投影，普通查询返回空。</returns>
    private static Projection? ScalarWriteInfo(Select select)
    {
        if (select.From.Table.Length != 0 || select.From.Query is not null || select.From.Arguments is not null
            || select.Where is not null || select.GroupBy.Count != 0 || select.Having is not null || select.Joins.Count != 0
            || select.Order.Count != 0 || select.Limit is not null || select.Offset is not null || select.RequiresContext || select.HasWindows
            || select.Columns.Count != 1)
            return null;
        var projection = select.Columns[0];
        return projection.Expr.Args.Length == 0 && projection.Expr.Op is "LAST_INSERT_ROWID" or "CHANGES" ? projection : null;
    }

    /// <summary>生成与 SQLite 风格 ORM 预期匹配的整数标量结果。</summary>
    /// <param name="projection">原始返回值投影。</param>
    /// <param name="value">主键或受影响行数。</param>
    /// <returns>具有独立整数列的结果集。</returns>
    private static SqlResult WriteInfoResult(Projection projection, long value) =>
        new([projection.Alias ?? projection.Expr.Op.ToLowerInvariant() + "()"], [[value]], "WriteResult")
        {
            FieldTypes = [typeof(long)]
        };
}
