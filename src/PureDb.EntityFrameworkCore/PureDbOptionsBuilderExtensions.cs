using System.Data.Common;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;
using PureDb;
using PureDb.AdoNet;

namespace Microsoft.EntityFrameworkCore;

/// <summary>为 EF Core 配置以 PureDb 为存储引擎的关系型数据库上下文。</summary>
public static class PureDbOptionsBuilderExtensions
{
    /// <summary>配置上下文使用原生 PureDb 文件，每个上下文创建自己的连接。</summary>
    /// <param name="builder">要配置的 EF Core 选项。</param>
    /// <param name="connectionString">PureDb 连接字符串，例如 Data Source=app。</param>
    /// <param name="encryption">可选的文件加密凭据。</param>
    /// <returns>原有选项构造器。</returns>
    public static DbContextOptionsBuilder UsePureDb(this DbContextOptionsBuilder builder, string connectionString, DatabaseEncryption? encryption = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        builder.UseSqlite(connectionString);
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(new PureDbOptions(encryption));
        return builder.ReplaceService<IRelationalConnection, PureDbRelationalConnection>()
            .ReplaceService<IRelationalDatabaseCreator, PureDbDatabaseCreator>()
            .ReplaceService<IUpdateSqlGenerator, PureDbUpdateSqlGenerator>()
            .ReplaceService<IQueryableMethodTranslatingExpressionVisitorFactory, PureDbQueryVisitorFactory>()
            .ReplaceService<IMigrationsSqlGenerator, PureDbSchemaSqlGenerator>();
    }

    /// <summary>配置指定类型的上下文使用原生 PureDb 文件。</summary>
    /// <typeparam name="TContext">要配置的上下文类型。</typeparam>
    /// <param name="builder">要配置的强类型选项。</param>
    /// <param name="connectionString">PureDb 连接字符串。</param>
    /// <param name="encryption">可选的文件加密凭据。</param>
    /// <returns>原有强类型选项构造器。</returns>
    public static DbContextOptionsBuilder<TContext> UsePureDb<TContext>(this DbContextOptionsBuilder<TContext> builder,
        string connectionString, DatabaseEncryption? encryption = null) where TContext : DbContext
    {
        UsePureDb((DbContextOptionsBuilder)builder, connectionString, encryption);
        return builder;
    }
}

/// <summary>将数据库凭据保存在上下文配置中，不写入连接字符串或服务缓存键。</summary>
/// <param name="encryption">原生文件的可选加密凭据。</param>
internal sealed class PureDbOptions(DatabaseEncryption? encryption) : IDbContextOptionsExtension
{
    private ExtensionInfo? _info;

    /// <summary>为当前上下文创建连接时使用的凭据。</summary>
    internal DatabaseEncryption? Encryption => encryption;

    /// <summary>用于 EF Core 服务缓存和诊断的配置元数据。</summary>
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <summary>注册扩展自身的服务，关系型服务由配置方法替换。</summary>
    /// <param name="services">EF Core 使用的服务集合。</param>
    public void ApplyServices(IServiceCollection services) { }

    /// <summary>验证此扩展的选项，连接字符串在打开连接时校验。</summary>
    /// <param name="options">当前上下文的选项。</param>
    public void Validate(IDbContextOptions options) { }

    /// <summary>报告配置名称而不记录任何凭据信息。</summary>
    /// <param name="extension">元数据对应的配置扩展。</param>
    private sealed class ExtensionInfo(PureDbOptions extension) : DbContextOptionsExtensionInfo(extension)
    {
        /// <summary>SQLite 的关系型翻译服务负责识别数据库提供程序。</summary>
        public override bool IsDatabaseProvider => false;

        /// <summary>用于诊断的无凭据标记。</summary>
        public override string LogFragment => "PureDb ";

        /// <summary>连接凭据不影响所注册服务的类型或共享方式。</summary>
        /// <returns>固定的服务缓存哈希。</returns>
        public override int GetServiceProviderHashCode() => 0;

        /// <summary>判断两份配置可否复用同一服务容器。</summary>
        /// <param name="other">要比较的配置元数据。</param>
        /// <returns>两个配置扩展均为 PureDb 时返回真。</returns>
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        /// <summary>添加无凭据的提供程序标记。</summary>
        /// <param name="debugInfo">诊断信息字典。</param>
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["PureDb:Configured"] = "1";
    }
}

/// <summary>使用 PureDb ADO.NET 连接执行 EF Core 生成的关系型命令。</summary>
/// <param name="dependencies">当前上下文的关系型依赖。</param>
internal sealed class PureDbRelationalConnection(RelationalConnectionDependencies dependencies) : RelationalConnection(dependencies)
{
    /// <summary>按上下文创建托管连接，避免多个上下文意外共享连接状态。</summary>
    /// <returns>尚未打开的 PureDb 连接。</returns>
    protected override DbConnection CreateDbConnection() => new PureDbConnection(GetValidatedConnectionString())
    {
        Encryption = Dependencies.ContextOptions.FindExtension<PureDbOptions>()?.Encryption
    };
}

/// <summary>翻译通用 LINQ 查询，不探测另外安装的原生 SQLite 版本。</summary>
/// <param name="dependencies">EF Core 的通用表达式翻译依赖。</param>
/// <param name="relationalDependencies">关系型查询服务。</param>
internal sealed class PureDbQueryVisitorFactory(QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
    RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies) : IQueryableMethodTranslatingExpressionVisitorFactory
{
    /// <summary>创建一次编译所使用的通用关系型表达式访问器。</summary>
    /// <param name="queryCompilationContext">当前查询的编译上下文。</param>
    /// <returns>将 LINQ 转换成关系型查询节点的访问器。</returns>
    public QueryableMethodTranslatingExpressionVisitor Create(QueryCompilationContext queryCompilationContext) =>
        new RelationalQueryableMethodTranslatingExpressionVisitor(dependencies, relationalDependencies, (RelationalQueryCompilationContext)queryCompilationContext);
}

/// <summary>复用 EF Core 的 RETURNING 生成器处理生成值和并发检查。</summary>
/// <param name="dependencies">EF Core 的 SQL 生成依赖。</param>
internal sealed class PureDbUpdateSqlGenerator(UpdateSqlGeneratorDependencies dependencies) : UpdateSqlGenerator(dependencies)
{
}

/// <summary>使用关系型建表生成器，不生成 SQLite 专有的自增关键字。</summary>
/// <param name="dependencies">EF Core 的关系型模式生成依赖。</param>
internal sealed class PureDbSchemaSqlGenerator(MigrationsSqlGeneratorDependencies dependencies) : MigrationsSqlGenerator(dependencies)
{
}

/// <summary>使用 PureDb 的文件名和模式目录实现 EF Core 的初次建库。</summary>
/// <param name="dependencies">EF Core 的关系型建库依赖。</param>
internal sealed class PureDbDatabaseCreator(RelationalDatabaseCreatorDependencies dependencies) : RelationalDatabaseCreator(dependencies)
{
    /// <summary>按原生文件规则解析路径，存在性检查不会新建文件。</summary>
    /// <returns>文件存在时返回真。</returns>
    public override bool Exists() => File.Exists(PureDb.Database.ResolveFilePath(Dependencies.Connection.DbConnection.DataSource));

    /// <summary>验证已有文件可以用当前连接配置和加密凭据打开。</summary>
    /// <returns>可以打开现有数据库时返回真。</returns>
    public override bool CanConnect()
    {
        try
        {
            if (!Exists())
                return false;
            Create();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>检查取消信号后验证连接，底层文件打开在当前线程执行。</summary>
    /// <param name="cancellationToken">调用方的取消信号。</param>
    /// <returns>是否能用当前配置打开现有数据库。</returns>
    public override Task<bool> CanConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CanConnect());
    }

    /// <summary>通过 PureDb 连接创建空数据库。</summary>
    public override void Create()
    {
        Dependencies.Connection.Open();
        Dependencies.Connection.Close();
    }

    /// <summary>检查原生目录中是否已有用户表。</summary>
    /// <returns>存在至少一张用户表时返回真。</returns>
    public override bool HasTables()
    {
        Dependencies.Connection.Open();
        try
        {
            return Dependencies.Connection.DbConnection.GetSchema("Tables").Rows.Count != 0;
        }
        finally
        {
            Dependencies.Connection.Close();
        }
    }

    /// <summary>数据库文件删除需要由应用在所有连接关闭后显式处理。</summary>
    public override void Delete() => throw new NotSupportedException("Close all connections and manage the PureDb file explicitly.");
}
