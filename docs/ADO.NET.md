# PureDb ADO.NET 提供程序

命名空间：`PureDb.AdoNet`。与数据库核心一同编译到 `PureDb.dll`，目标 .NET 10，仅使用标准库。

SQLite 原地兼容后端另见 [独立兼容库](SQLITE-COMPATIBILITY.md)：引用 `PureDb.SqliteCompatibility`，使用其 `SqliteConnection` / `SqliteProviderFactory`，命令、参数、读取器和事务复用本提供程序。兼容连接默认 `Access=Exclusive;Durability=Full`；其文件格式、锁和写入成本限制与默认 PureDb 内核不同。 可在 Open 前设置 `EnableIncrementalUpdates=true`，Linux 还须 `LinuxExclusiveProcess=true`；选项是连接属性，不能放入连接字符串。支持范围、回退情况与两平台性能见 [兼容支持范围](SQLITE-COMPATIBILITY.md)。

## 连接与参数

```csharp
using System.Data.Common;
using PureDb.AdoNet;

DbProviderFactories.RegisterFactory("PureDb", PureDbProviderFactory.Instance);
DbProviderFactory factory = DbProviderFactories.GetFactory("PureDb");
await using DbConnection connection = factory.CreateConnection()!;
connection.ConnectionString = new DbConnectionStringBuilder
{
    ["Data Source"] = "data/app.dbx",
    ["Access"] = "Shared",
    ["Durability"] = "Full"
}.ConnectionString;
await connection.OpenAsync();

using DbCommand command = connection.CreateCommand();
command.CommandText = "CREATE TABLE IF NOT EXISTS users(id INTEGER PRIMARY KEY,name TEXT NOT NULL)";
await command.ExecuteNonQueryAsync();
command.CommandText = "INSERT INTO users VALUES(@id,@name)";
DbParameter id = command.CreateParameter();
id.ParameterName = "id"; id.Value = 1L; command.Parameters.Add(id);
DbParameter name = command.CreateParameter();
name.ParameterName = "name"; name.Value = "中文名字"; command.Parameters.Add(name);
command.Prepare();
await command.ExecuteNonQueryAsync();
command.CommandText = "SELECT id,name FROM users WHERE id=@id";
await using DbDataReader reader = await command.ExecuteReaderAsync();
while (await reader.ReadAsync())
    Console.WriteLine($"{reader.GetInt64(0)}: {reader.GetString(1)}");
```

支持 `@name`、`:name`、`$name` 和 `?1` 参数。不带名称的参数依次绑定 `?1`、`?2`。传入 `DBNull.Value` 对应 SQL NULL；读取 NULL 返回 `DBNull.Value`，可用 `IsDBNull()` 判断。参数只支持 Input。文本值始终使用 UTF-8 存储。

| 连接选项 | 默认 | 说明 |
|---|---|---|
| Data Source | 必填 | 数据库文件路径；路径含分号时用 DbConnectionStringBuilder |
| Access | Shared | Shared 允许多个连接/进程；Exclusive 限单实例 |
| Durability | Full | Full 返回前刷盘；Buffered 可能在断电时丢失已确认写入 |
| Cache Bytes | 67108864 | 页缓存字节预算，粒度 4 KiB |
| SQL Cache Bytes | 67108864 | SQL 表缓存估算预算，包含索引/派生列等额外结构的估算而非进程内存硬上限 |
| Pooling | false | 仅支持 false；当前没有连接池 |

原生连接的文件加密通过对象属性设置。打开前设置 `connection.Encryption = DatabaseEncryption.FromKey(key)` 或 `DatabaseEncryption.FromPassword(password)`。连接字符串中无需携带密钥。SQLite 文件兼容连接保持标准格式。示例见[数据库加密](ENCRYPTION.md)。

未知选项直接报错。核心 SQL 类型为 INTEGER、REAL、TEXT、BLOB、JSON、JSONB；INTEGER 映射 Int64，REAL 映射 Double。DateTime/DateTimeOffset 参数写为 ISO 8601 文本，Guid 写为文本；Decimal 依核心规则转换为 Double，不能用于要求精确十进制的金额。整数主键范围仍为 `[0, 2^40)`，不是完整 SQLite 类型系统兼容层。

## 事务与批量写入

```csharp
await using DbTransaction transaction = await connection.BeginTransactionAsync();
using DbCommand insert = connection.CreateCommand();
insert.Transaction = transaction;
insert.CommandText = "INSERT INTO users VALUES(@id,@name)";
DbParameter rowId = insert.CreateParameter();
rowId.ParameterName = "id"; insert.Parameters.Add(rowId);
DbParameter rowName = insert.CreateParameter();
rowName.ParameterName = "name"; insert.Parameters.Add(rowName);
for (int i = 100; i < 1100; i++)
{
    rowId.Value = (long)i;
    rowName.Value = "用户" + i;
    await insert.ExecuteNonQueryAsync();
}
await transaction.CommitAsync();
```

采用乐观 Serializable 隔离：变更暂存，不向其他连接暴露，事务内查询可以读到自己的修改。每条语句与最终提交都会验证全局提交版本；其他连接的提交或文件压缩可能使事务发生冲突，抛出 `DBConcurrencyException`。调用方必须重做整个事务；这是保守的冲突检测，没有逐行 MVCC。提交时所有变更合成一笔原子日志事务。

默认隔离级别和显式 Serializable 均可用；其他隔离级别和嵌套 BeginTransaction 不受支持。显式事务中所有命令必须设置 `command.Transaction`。普通约束或触发器错误回滚当前语句，事务可修正后继续；延迟外键检查失败的 Commit 也保留事务。版本冲突仍要求整体回滚重试。Dispose 未提交事务、关闭连接均回滚。发生 I/O 故障时提交结果可能不确定，需重新打开并核查，不能盲目重试非幂等外部副作用。

`preview.2` 支持 `SupportsSavepoints`、`Save(name)`、`Rollback(name)`、`Release(name)` 及异步对应方法。SQL SAVEPOINT / ROLLBACK TO / RELEASE 也可在该事务中执行；通过 BeginTransaction 创建的事务应由事务对象 Commit / Rollback 结束，内部 SQL BEGIN / COMMIT / 完整 ROLLBACK 会报错。没有 ADO.NET 显式事务时，可用命令执行 SQL BEGIN / COMMIT；Shared 只支持 DEFERRED。完整语法和边界见 [SQL 清单](SQL-SUPPORT.md)。

批量写入应分成合理大小的事务（例如每笔 1000 行），复用命令和参数，尽量提供主键。原生 `SqlDatabase.ExecuteTransactionAsync` 仍可用于一次性提交命令集合。当前不提供 SqlBulkCopy 类；单笔事务受默认 64 MiB 日志帧限制。

### 共享写入队列

自 1.2.0 起，同一进程内向同一文件写入的调用方可以共享一个 `PureDbWriterQueue` 实例。为每个并发任务使用独立的已打开连接。进入队列后才建立事务，回调成功后自动提交。

```csharp
// 在应用启动时创建一次，传给所有写入任务。
var writers = new PureDb.AdoNet.PureDbWriterQueue();

await writers.ExecuteAsync(connection, async (tx, token) =>
{
    using var cmd = connection.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "UPDATE users SET balance=balance+1 WHERE id=@id";
    cmd.Parameters.AddWithValue("@id", 1L);
    await cmd.ExecuteNonQueryAsync(token);
}, cancellationToken);
```

等待可取消。回调内不要嵌套使用同一队列或手动结束事务。队列不会自动重放回调、I/O 失败或外部副作用。其他进程、普通事务和自动提交操作都能绕过队列，仍可能触发 `DBConcurrencyException`。如需重试，只在确认整笔事务未提交、业务可安全重放时设置有限次数和退避时间。

## 读取、DataTable 和 DataAdapter

```csharp
using var select = new PureDbCommand("SELECT id,name FROM users ORDER BY id", (PureDbConnection)connection);
using var adapter = new PureDbDataAdapter(select);
var table = new System.Data.DataTable();
adapter.Fill(table);
```

支持同步/异步入口、ExecuteNonQuery、ExecuteScalar、ExecuteReader、多条 SELECT 的 NextResult、字段名称/类型、空结果基本字段类型、GetValues、GetBytes/GetChars 分段读取、DataTable.Load、DataAdapter.Fill。DataAdapter.Update 需要手工配置 InsertCommand/UpdateCommand/DeleteCommand 和参数 SourceColumn；没有自动生成 DML 的 CommandBuilder。

原生模式从 `1.1.0` 起支持 `ExecuteReader` 和 `ExecuteScalar` 执行包含写入的批次。可用 `INSERT ... RETURNING id` 获取生成值，或通过 `NextResult` 读取批次中的多个结果集。任一语句失败时撤销整个批次。`RecordsAffected` 统计直接修改的行数，纯查询返回 `-1`。`SchemaOnly` 拒绝包含写入的批次。`ReadPrimaryKey` 可通过打开的连接直接读取整数主键，沿用该连接的活动事务。

支持 `GetSchema("Tables")`、`GetSchema("Columns")` 及限制条件，目前只枚举已提交的基表，不提供视图和事务内模式目录。读取器基于已物化的结果集，遍历时不持有数据库锁；这不是大型结果的流式游标。SequentialAccess 不会减少物化内存，SchemaOnly 目前也会先执行只读查询再抑制行输出。动态 JSON 提取和全 NULL 表达式的空结果字段类型可能为 Object。KeyInfo 元数据尚未实现，显式请求会报错。

## 并发、取消和兼容边界

连接、命令、事务对象不支持调用方并发执行；多线程使用各自连接并选择 Shared。Shared 保留文件句柄、通过协调戳读取已提交快照，日志追赶和提交仍通过命名 Mutex 协调。跨进程压缩、进程退出和提交可见性有专门测试；未宣称具备 SQLite WAL 的完整并发模型。

取消令牌支持调用开始前检查和写队列/临界区准入取消；写请求一旦准入，等待确定的提交结果，避免把成功提交误报为取消。同步查询/事务内求值不能在中途被强制打断；CommandTimeout/Cancel 对读取在执行前后检查，对写入适用准入规则。异步入口不表示扫描已改为异步 I/O。

存储过程、输出参数、ADO.NET 连接池、分布式/环境事务、自动 CommandBuilder 和完整的 SQLite `PRAGMA` 超出当前支持范围。可选的 EF Core、FreeSql 和 SqlSugar 集成包见 [ORM 接入指南](ORM.md)。

验证命令：

```powershell
dotnet run -c Release --project tests/PureDb.AdoNetTests
```

接口约定参考 [.NET DbConnection](https://learn.microsoft.com/en-us/dotnet/api/system.data.common.dbconnection?view=net-10.0)。Full/Buffered 与 SQLite WAL 同步行为的对比参考 [SQLite WAL 文档](https://www.sqlite.org/wal.html)；两者的 Buffered 持久化过程不同，不能将吞吐倍率当成相同断电保证。

GetFieldType 与 GetSchemaTable 由实际 NativeAOT 程序验证。应用提供的反射与动态代码仍需满足 AOT 约束。1.0.0 的核心 SQL、ADO.NET 和 SQLite C API 耗时见[全面性能报告](STABLE-PERFORMANCE.md)。
