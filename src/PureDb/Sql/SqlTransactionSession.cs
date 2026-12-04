using System.Data;

namespace PureDb;
/// <remarks>本部分提供显式事务、全局版本冲突检查和 ADO.NET 结果类型描述缓存。</remarks>
public sealed partial class SqlDatabase
{
    private readonly Dictionary<Select, IReadOnlyList<Type>> _descriptions = [];
    private long _descriptionVersion = -1;
    /// <summary>在当前快照上创建带全局版本检查的乐观事务会话。</summary>
    /// <returns>本次绑定、解析或查询得到的结果对象；生命周期见方法说明。</returns>
    internal TransactionSession BeginSession()
    {
        if (_sqlTransaction is not null)
            throw new SqlException("Transaction already active");
        return _storage.Read(s => new TransactionSession(this, s));
    }

    /// <summary>在一个一致快照上执行已经解析的只读语句。</summary>
    /// <param name="statements">已经解析的只读语句。</param>
    /// <param name="parameters">语句参数。</param>
    /// <returns>按语句顺序返回的结果集合。</returns>
    private IReadOnlyList<SqlResult> QueryResults(List<SqlStatement> statements, IReadOnlyDictionary<string, object?> parameters)
    {
        if (_storage is Database database)
            return database.Read(static (snapshot, state) => state.Owner.QueryResults(new SqlSession(state.Owner, snapshot), state.Statements, state.Parameters),
                (Owner: this, Statements: statements, Parameters: parameters));
        return _storage.Read(snapshot => QueryResults(new SqlSession(this, snapshot), statements, parameters));
    }

    /// <summary>按顺序执行同一会话中的只读语句。</summary>
    /// <param name="session">当前执行会话。</param>
    /// <param name="statements">已经解析的只读语句。</param>
    /// <param name="parameters">语句参数。</param>
    /// <returns>按语句顺序返回的结果集合。</returns>
    private IReadOnlyList<SqlResult> QueryResults(SqlSession session, List<SqlStatement> statements, IReadOnlyDictionary<string, object?> parameters)
    {
        var results = new SqlResult[statements.Count];
        for (int i = 0; i < statements.Count; i++)
        {
            if (statements[i] is not Select select)
                throw new SqlException("Reader requires SELECT statements");
            results[i] = QueryResult(session, select, parameters);
        }
        return results;
    }

    /// <summary>执行 SELECT 并补充按模式版本复用的 ADO.NET 类型元数据。</summary>
    /// <param name="session">当前执行会话。</param>
    /// <param name="select">已经解析的 SELECT 节点。</param>
    /// <param name="parameters">语句参数。</param>
    /// <returns>包含列类型描述的物化结果。</returns>
    private SqlResult QueryResult(SqlSession session, Select select, IReadOnlyDictionary<string, object?> parameters)
    {
        var result = session.Query(select, parameters);
        if (result.FieldTypes.Count == result.Columns.Count)
            return result;

        static bool Parameter(Expr e) => e.Op == "parameter" || e.Args.Any(Parameter);
        if (session.SchemaChanged || select.Columns.Any(p => Parameter(p.Expr)))
            result.FieldTypes = session.Describe(select, parameters);
        else
            lock (_cacheGate)
            {
                if (_descriptionVersion != session.SchemaVersion || _descriptions.Count > 1024)
                {
                    _descriptions.Clear();
                    _descriptionVersion = session.SchemaVersion;
                }

                if (!_descriptions.TryGetValue(select, out var types))
                    _descriptions[select] = types = session.Describe(select, parameters);
                result.FieldTypes = types;
            }
        return result;
    }

    /// <summary>解析 SQL 并缓存语法树，不捕获参数值或查询结果。</summary>
    /// <param name = "text">待匹配的词法文本或 JSON 文本。</param>
    internal void Prepare(string text) => Parse(text);
    /// <summary>在读取保护期间取得当前不可变模式目录。</summary>
    /// <returns>本次绑定、解析或查询得到的结果对象；生命周期见方法说明。</returns>
    internal SqlCatalog Schema() => _storage.Read(Catalog);
    // 乐观可串行化事务：每次读取、执行语句和提交都校验同一个全局已提交版本，
    // 未提交变更只保存在当前事务中。
    /// <summary>乐观显式事务，暂存变更并在每次访问和提交时检查全局版本。</summary>
    /// <param name = "owner">拥有函数注册和计划缓存的 SQL 数据库。</param>
    /// <param name = "snapshot">在当前读取保护期内有效的存储快照。</param>
    internal sealed class TransactionSession(SqlDatabase owner, ISqlSnapshot snapshot)
    {
        private readonly long _version = snapshot.Version;
        private readonly SqlSession _session = new(owner, snapshot);
        private bool _ended, _failed;
        private readonly object _sync = new();
        private readonly List<(string Name, SqlSession.SaveState State)> _savepoints = [];
        /// <summary>当前事务是否已经结束。</summary>
        internal bool Ended
        {
            get
            {
                lock (_sync)
                    return _ended;
            }
        }

        /// <summary>当前命名保存点的数量。</summary>
        internal int SavepointCount
        {
            get
            {
                lock (_sync)
                    return _savepoints.Count;
            }
        }

        /// <summary>判断 RELEASE 是否会移除最外层保存点，缺失名称由正式操作报错。</summary>
        /// <param name = "name">保存点名称。</param>
        /// <returns>最近同名保存点位于栈底时为 true。</returns>
        internal bool IsOutermostRelease(string name)
        {
            lock (_sync)
                return _savepoints.FindLastIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == 0;
        }

        /// <summary>验证事务尚未结束或失败，并确保已提交全局版本没有变化。</summary>
        /// <param name = "current">用于验证事务版本的当前已提交快照。</param>
        private void Check(ISqlSnapshot current)
        {
            if (_ended || _failed)
                throw new InvalidOperationException("Transaction is complete or failed; rollback required");
            if (current.Version != _version)
            {
                _failed = true;
                throw new DBConcurrencyException("Committed data changed; rollback and retry the transaction");
            }
        }

        /// <summary>在事务同步保护中执行语句并暂存变更，执行失败后要求回滚。</summary>
        /// <param name = "text">待匹配的词法文本或 JSON 文本。</param>
        /// <param name = "parameters">本次调用的参数值或编译期间收集的参数名称。</param>
        /// <returns>按方法规定计算的数量、位置、版本或比较结果。</returns>
        public int Execute(string text, IReadOnlyDictionary<string, object?> parameters)
        {
            int count = 0;
            foreach (var statement in owner.Parse(text))
            {
                if (statement is SqlTransactionControl control)
                {
                    switch (control.Action)
                    {
                        case "SAVEPOINT":
                            Save(control.Name!);
                            break;
                        case "ROLLBACK TO":
                            RollbackTo(control.Name!);
                            break;
                        case "RELEASE":
                            Release(control.Name!);
                            break;
                        default:
                            throw new SqlException("Use the ADO.NET transaction object to begin, commit or roll back its transaction");
                    }
                }
                else
                    count += ExecuteStatement(statement, parameters);
            }

            return count;
        }

        /// <summary>在同一快照中执行一条语句，SQL 失败只回滚该语句。</summary>
        /// <param name = "statement">待执行语句。</param>
        /// <param name = "parameters">输入参数。</param>
        /// <returns>直接受影响行数。</returns>
        internal int ExecuteStatement(SqlStatement statement, IReadOnlyDictionary<string, object?> parameters)
        {
            lock (_sync)
                return owner._storage.Read(current =>
                {
                    Check(current);
                    var before = _session.SaveStateAtCurrent();
                    try
                    {
                        return _session.Execute(statement, parameters);
                    }
                    catch
                    {
                        _session.RestoreState(before);
                        throw;
                    }
                    finally
                    {
                        if (_savepoints.Count == 0)
                            _session.ForgetUndo();
                    }
                });
        }

        /// <summary>创建命名保存点，允许同名嵌套并按最近名称解析。</summary>
        /// <param name = "name">保存点名称。</param>
        internal void Save(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            lock (_sync)
                owner._storage.Read(current =>
                {
                    Check(current);
                    _savepoints.Add((name, _session.SaveStateAtCurrent()));
                    return 0;
                });
        }

        /// <summary>回滚到最近同名保存点，保留该保存点并删除其后的保存点。</summary>
        /// <param name = "name">保存点名称。</param>
        internal void RollbackTo(string name)
        {
            lock (_sync)
                owner._storage.Read(current =>
                {
                    Check(current);
                    int index = _savepoints.FindLastIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (index < 0)
                        throw new SqlException("No such savepoint: " + name);
                    _session.RestoreState(_savepoints[index].State);
                    _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                    return 0;
                });
        }

        /// <summary>释放最近同名保存点及其内部保存点，不立即写入文件。</summary>
        /// <param name = "name">保存点名称。</param>
        internal void Release(string name)
        {
            lock (_sync)
                owner._storage.Read(current =>
                {
                    Check(current);
                    int index = _savepoints.FindLastIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (index < 0)
                        throw new SqlException("No such savepoint: " + name);
                    _savepoints.RemoveRange(index, _savepoints.Count - index);
                    if (_savepoints.Count == 0)
                        _session.ForgetUndo();
                    return 0;
                });
        }

        /// <summary>在活动事务快照上执行一个已解析的 SELECT。</summary>
        /// <param name="select">待执行的 SELECT 节点。</param>
        /// <param name="parameters">查询参数。</param>
        /// <returns>带列元数据的事务可见查询结果。</returns>
        internal SqlResult Query(Select select, IReadOnlyDictionary<string, object?> parameters)
        {
            lock (_sync)
                return owner._storage.Read(current =>
                {
                    Check(current);
                    return owner.QueryResult(_session, select, parameters);
                });
        }

        /// <summary>在当前事务快照上查询已经解析的 SELECT。</summary>
        /// <param name="statements">只读语句集合。</param>
        /// <param name="parameters">查询参数。</param>
        /// <returns>事务可见的查询结果。</returns>
        internal IReadOnlyList<SqlResult> Query(List<SqlStatement> statements, IReadOnlyDictionary<string, object?> parameters)
        {
            lock (_sync)
                return owner._storage.Read(s =>
                {
                    Check(s);
                    return owner.QueryResults(_session, statements, parameters);
                });
        }

        /// <summary>在活动事务的可见数据上直接读取整数主键。</summary>
        /// <param name="table">目标表名。</param>
        /// <param name="id">要查找的整数主键。</param>
        /// <param name="columns">返回的列名。</param>
        /// <returns>事务可见的记录或空结果。</returns>
        internal SqlResult ReadPrimaryKey(string table, long id, string[] columns)
        {
            lock (_sync)
                return owner._storage.Read(current =>
                {
                    Check(current);
                    return _session.ReadPrimaryKey(table, id, columns);
                });
        }

        /// <summary>在活动事务中执行读写批次，失败时撤销该批次。</summary>
        /// <param name="statements">已解析的读写语句。</param>
        /// <param name="parameters">批次参数。</param>
        /// <returns>返回行与受影响行数。</returns>
        internal SqlReaderResult ReadWriteResults(List<SqlStatement> statements, IReadOnlyDictionary<string, object?> parameters)
        {
            lock (_sync)
                return owner._storage.Read(current =>
                {
                    Check(current);
                    var before = _session.SaveStateAtCurrent();
                    try
                    {
                        return owner.ReadWriteResults(_session, statements, parameters);
                    }
                    catch
                    {
                        _session.RestoreState(before);
                        throw;
                    }
                    finally
                    {
                        if (_savepoints.Count == 0)
                            _session.ForgetUndo();
                    }
                });
        }

        /// <summary>冻结暂存变更，在存储写入保护期间再次验证版本，然后原子提交。</summary>
        /// <param name = "token">取消请求；原子提交开始后需完成提交或回滚。</param>
        /// <returns>表示操作最终完成的任务。</returns>
        public async ValueTask CommitAsync(CancellationToken token)
        {
            Mutation[] changes;
            lock (_sync)
            {
                if (_ended || _failed)
                    throw new InvalidOperationException("Transaction cannot commit");
                owner._storage.Read(current =>
                {
                    Check(current);
                    _session.ValidateForeignKeys(true);
                    return 0;
                });
                changes = _session.Mutations.Values.ToArray();
                _ended = true;
            }

            await owner._storage.TransformAsync(s =>
            {
                if (s.Version != _version)
                    throw new DBConcurrencyException("Committed data changed; transaction was not committed");
                return (changes, 0);
            }, token).ConfigureAwait(false);
        }

        /// <summary>标记事务结束并丢弃全部私有暂存变更。</summary>
        public void Rollback()
        {
            lock (_sync)
            {
                _ended = true;
                _session.ResetState();
                _savepoints.Clear();
            }
        }
    }
}
