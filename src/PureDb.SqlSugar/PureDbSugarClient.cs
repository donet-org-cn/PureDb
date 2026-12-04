using System.Data;
using System.Data.Common;
using global::SqlSugar;
using PureDb.AdoNet;

namespace PureDb.SqlSugar;

/// <summary>在原生 PureDb 文件上运行 SqlSugar 的单库客户端。</summary>
public sealed class PureDbSugarClient : SqlSugarProvider
{
    /// <summary>创建 SqlSugar 客户端，数据库在第一次使用时打开。</summary>
    /// <param name="connectionString">PureDb 原生文件连接字符串。</param>
    /// <param name="encryption">可选的文件加密凭据。</param>
    /// <param name="autoCloseConnection">每次操作后关闭连接；默认保持连接直至释放客户端。</param>
    public PureDbSugarClient(string connectionString, DatabaseEncryption? encryption = null, bool autoCloseConnection = false)
        : base(new ConnectionConfig
        {
            ConnectionString = connectionString,
            DbType = global::SqlSugar.DbType.Sqlite,
            InitKeyType = InitKeyType.Attribute,
            IsAutoCloseConnection = autoCloseConnection
        })
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ContextAdo = new PureDbSugarAdo(encryption) { Context = this };
    }

    /// <summary>使用 PureDb 模式目录执行受支持的初次建表，不运行 SQLite 模式迁移。</summary>
    public override ICodeFirst CodeFirst => new PureDbSugarCodeFirst { Context = this };
}

/// <summary>把 SqlSugar 命令与参数绑定到当前 PureDb 客户端的连接。</summary>
/// <param name="encryption">可选的文件加密凭据。</param>
internal sealed class PureDbSugarAdo(DatabaseEncryption? encryption) : AdoProvider
{
    /// <summary>当前客户端的独立托管连接，不使用进程级自定义提供程序设置。</summary>
    public override IDbConnection Connection
    {
        get => _DbConnection ??= new PureDbConnection(Context.CurrentConnectionConfig.ConnectionString) { Encryption = encryption };
        set => _DbConnection = value is null or PureDbConnection ? value : throw new ArgumentException("Expected a PureDb connection.");
    }

    /// <summary>将 SqlSugar 参数转换为 PureDb 输入参数。</summary>
    /// <param name="parameters">待绑定的 SqlSugar 参数，可为空。</param>
    /// <returns>归属于本次命令的参数对象。</returns>
    public override IDataParameter[] ToIDbDataParameter(params SugarParameter[] parameters) =>
        parameters is null ? [] : parameters.Select(parameter => new PureDbParameter(parameter.ParameterName, parameter.Value)
        {
            DbType = parameter.DbType,
            IsNullable = parameter.IsNullable,
            Direction = parameter.Direction == 0 ? ParameterDirection.Input : parameter.Direction,
            Size = parameter.Size
        }).ToArray();

    /// <summary>从本客户端连接创建和配置 SQL 命令。</summary>
    /// <param name="sql">SqlSugar 已生成的参数化文本。</param>
    /// <param name="parameters">传给命令的参数。</param>
    /// <returns>绑定当前连接和事务的托管命令。</returns>
    public override DbCommand GetCommand(string sql, SugarParameter[] parameters)
    {
        CheckConnection();
        var command = ((PureDbConnection)Connection).CreateCommand();
        try
        {
            command.CommandText = sql;
            command.CommandTimeout = CommandTimeOut;
            command.CommandType = CommandType;
            command.Transaction = (DbTransaction?)Transaction;
            command.Parameters.AddRange(ToIDbDataParameter(parameters));
            return command;
        }
        catch
        {
            command.Dispose();
            throw;
        }
    }

    /// <summary>创建供 DataTable 查询使用的纯托管数据适配器。</summary>
    /// <returns>未绑定命令的数据适配器。</returns>
    public override global::SqlSugar.IDataAdapter GetAdapter() => new SugarDataAdapter();

    /// <summary>给数据适配器绑定此次 SELECT 的命令。</summary>
    /// <param name="adapter">关联的 PureDb 数据适配器。</param>
    /// <param name="command">当前读取命令。</param>
    public override void SetCommandToAdapter(global::SqlSugar.IDataAdapter adapter, DbCommand command) =>
        ((SugarDataAdapter)adapter).SelectCommand = command;

    /// <summary>启动 SqlSugar 事务，连接使用 PureDb 的默认隔离级别。</summary>
    /// <param name="transactionName">SqlSugar 兼容签名中的事务名称。</param>
    public override void BeginTran(string transactionName) => BeginTran();

    /// <summary>按指定的受支持隔离级别启动事务。</summary>
    /// <param name="iso">事务隔离级别。</param>
    /// <param name="transactionName">SqlSugar 兼容签名中的事务名称。</param>
    public override void BeginTran(IsolationLevel iso, string transactionName) => BeginTran(iso);

    /// <summary>桥接 SqlSugar 的 DataSet 填充接口与 PureDb 的数据适配器。</summary>
    private sealed class SugarDataAdapter : global::SqlSugar.IDataAdapter
    {
        /// <summary>从当前连接读取数据的命令。</summary>
        internal DbCommand? SelectCommand { get; set; }

        /// <summary>用当前查询填充调用方的数据集。</summary>
        /// <param name="dataSet">需要填充的数据集。</param>
        public void Fill(DataSet dataSet)
        {
            using var adapter = new PureDbDataAdapter { SelectCommand = SelectCommand };
            adapter.Fill(dataSet);
        }
    }
}

/// <summary>初始化 SqlSugar 实体的表结构，核对已有表而不执行自动迁移。</summary>
internal sealed class PureDbSugarCodeFirst : SqliteCodeFirst
{
    /// <summary>为指定的实体建立持久化表。</summary>
    /// <param name="entityType">要同步的 SqlSugar 实体类型。</param>
    public override void InitTables(Type entityType)
    {
        var mapping = Context.EntityMaintenance;
        var entity = mapping.GetEntityInfo(entityType);
        var mappedColumns = entity.Columns.Where(c => !c.IsIgnore).ToArray();
        if (entityType.IsDefined(typeof(SplitTableAttribute), inherit: true) || !string.IsNullOrEmpty(entity.Discrimator) ||
            mappedColumns.Any(c => !string.IsNullOrEmpty(c.DefaultValue) || !string.IsNullOrEmpty(c.OldDbColumnName) ||
                c.IndexGroupNameList is { Length: > 0 } || c.UIndexGroupNameList is { Length: > 0 }))
            throw new NotSupportedException("SqlSugar split tables, discriminators, column defaults, renames and index groups require explicit PureDb schema.");
        string tableName = MappingTables.TryGetValue(entityType, out string? mapped) ? mapped : mapping.GetTableName(entityType);
        var columns = mappedColumns.Select(c => new OrmColumn(mapping.GetDbColumnName(c.PropertyName, entityType),
            c.PropertyInfo.PropertyType, c.IsNullable, c.IsPrimarykey, c.IsIdentity)).ToArray();
        var indexes = (entity.Indexs ?? []).Select(i => new OrmIndex(i.IndexName.Replace("{table}", tableName, StringComparison.Ordinal), i.IsUnique,
            i.IndexFields.Select(c => (mapping.GetDbColumnName(c.Key, entityType), c.Value == OrderByType.Desc)).ToArray())).ToArray();
        var ado = Context.Ado;
        var connection = (PureDbConnection)ado.Connection;
        bool openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
            ado.Open();
        try
        {
            if (OrmSchema.CreateTable(connection.Engine.Schema(), tableName, columns, indexes) is { } sql)
                ado.ExecuteCommand(sql);
        }
        finally
        {
            if (openedHere && Context.CurrentConnectionConfig.IsAutoCloseConnection && ado.Transaction is null)
                ado.Close();
        }
    }
}
