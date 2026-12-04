using System.Data.Common;
using global::FreeSql;
using global::FreeSql.Internal;
using global::FreeSql.Internal.CommonProvider;
using global::FreeSql.Internal.Model;
using global::FreeSql.Sqlite;
using PureDb.AdoNet;

namespace PureDb.FreeSql;

/// <summary>为 FreeSql 配置原生 PureDb 存储及受支持的初次建表操作。</summary>
public static class PureDbFreeSqlBuilderExtensions
{
    /// <summary>使用 PureDb 连接工厂与 FreeSql 的 SQLite 方言生成器。</summary>
    /// <param name="builder">要配置的 FreeSql 构造器。</param>
    /// <param name="connectionString">PureDb 原生数据库连接字符串。</param>
    /// <param name="encryption">可选的文件加密凭据。</param>
    /// <returns>原有构造器，可继续配置 FreeSql。</returns>
    public static FreeSqlBuilder UsePureDb(this FreeSqlBuilder builder, string connectionString, DatabaseEncryption? encryption = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseConnectionFactory(DataType.Sqlite, () => new PureDbConnection(connectionString) { Encryption = encryption },
            typeof(PureDbFreeSqlProvider<>));
    }
}

/// <summary>复用 SQLite 方言的实体操作，连接和初次建表由 PureDb 处理。</summary>
/// <typeparam name="TMark">FreeSql 实例的标记类型。</typeparam>
public sealed class PureDbFreeSqlProvider<TMark> : SqliteProvider<TMark>
{
    /// <summary>由 FreeSql 构造器创建适配的提供程序。</summary>
    /// <param name="masterConnectionString">由 FreeSql 传递的主库占位配置。</param>
    /// <param name="slaveConnectionStrings">由 FreeSql 传递的从库占位配置。</param>
    /// <param name="connectionFactory">创建 PureDb 连接的工厂。</param>
    public PureDbFreeSqlProvider(string? masterConnectionString, string[]? slaveConnectionStrings, Func<DbConnection> connectionFactory)
        : base(masterConnectionString, slaveConnectionStrings, connectionFactory)
    {
        CodeFirst = new PureDbCodeFirst(this, InternalCommonUtils, InternalCommonExpression, CodeFirst, connectionFactory);
    }
}

/// <summary>从 FreeSql 实体映射创建表，并沿用方言原有的参数元数据。</summary>
/// <param name="orm">持有侧文件连接与配置的 FreeSql 实例。</param>
/// <param name="utilities">FreeSql 标识符及实体映射工具。</param>
/// <param name="expressions">FreeSql 表达式翻译服务。</param>
/// <param name="original">原来的 SQLite 类型映射器。</param>
/// <param name="connectionFactory">创建 PureDb 连接的工厂。</param>
internal sealed class PureDbCodeFirst(IFreeSql orm, CommonUtils utilities, CommonExpression expressions, ICodeFirst original,
    Func<DbConnection> connectionFactory) : CodeFirstProvider(orm, utilities, expressions)
{
    /// <summary>取得 FreeSql 生成参数时所需的方言类型信息。</summary>
    /// <param name="type">适用的 CLR 属性类型。</param>
    /// <returns>FreeSql 方言的参数及类型映射。</returns>
    public override DbInfoResult GetDbInfo(Type type) => original.GetDbInfo(type);

    /// <summary>生成新表命令，使用单个快照核对已存在的表结构。</summary>
    /// <param name="objects">待初始化的实体表。</param>
    /// <returns>按实体顺序拼接的 DDL，已有表匹配时返回空字符串。</returns>
    protected override string GetComparisonDDLStatements(params TypeSchemaAndName[] objects)
    {
        using var connection = (PureDbConnection)connectionFactory();
        connection.Open();
        var catalog = connection.Engine.Schema();
        return string.Join(Environment.NewLine, objects.Select(item =>
        {
            var table = item.tableSchema;
            var tableName = string.IsNullOrEmpty(item.tableName) ? table.DbName : item.tableName;
            if (!string.IsNullOrEmpty(table.DbOldName) || table.ColumnsByPosition.Any(c => !string.IsNullOrEmpty(c.Attribute.OldName)))
                throw new NotSupportedException("FreeSql table and column renames require an explicit PureDb migration.");
            var columns = table.ColumnsByPosition.Select(c => new OrmColumn(c.Attribute.Name, c.Attribute.MapType ?? c.CsType,
                c.Attribute.IsNullable, c.Attribute.IsPrimary, c.Attribute.IsIdentity)).ToArray();
            var indexes = table.Indexes.Select(i => new OrmIndex(ReplaceIndexName(i.Name, tableName), i.IsUnique,
                i.Columns.Select(c => (c.Column.Attribute.Name, c.IsDesc)).ToArray())).ToArray();
            return OrmSchema.CreateTable(catalog, tableName, columns, indexes);
        }).Where(sql => sql is not null));
    }
}
