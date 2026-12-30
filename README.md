# PureDb · 纯 .NET 10 嵌入式数据库

[![CI](https://github.com/donet-org-cn/PureDb/actions/workflows/ci.yml/badge.svg)](https://github.com/donet-org-cn/PureDb/actions/workflows/ci.yml)
[![PureDb NuGet](https://img.shields.io/nuget/v/PureDb.svg?label=PureDb)](https://www.nuget.org/packages/PureDb)
[![SQLite 兼容包 NuGet](https://img.shields.io/nuget/v/PureDb.SqliteCompatibility.svg?label=SQLite%20%E5%85%BC%E5%AE%B9%E5%8C%85)](https://www.nuget.org/packages/PureDb.SqliteCompatibility)
[![MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

PureDb 是用于 .NET 应用本地存储的 C# 数据库，提供 SQL、键值读写、JSON、事务、ADO.NET 及文件加密。数据库在应用进程内运行，核心与 SQLite 文件兼容包均以 .NET 10 为目标，运行时无需原生 SQLite 库。

**正式版 `1.2.0`。** [PureDb](https://www.nuget.org/packages/PureDb/1.2.0) · [SQLite 兼容包](https://www.nuget.org/packages/PureDb.SqliteCompatibility/1.2.0) · [ORM 接入](docs/ORM.md) · [更新记录](CHANGELOG.md)

[快速开始](#快速开始) · [常用操作](#常用操作) · [ORM 接入](#可选的-orm-支持) · [SQLite 兼容用法](#sqlite-文件交换与原地读写) · [功能对比](#与-sqlite-的功能对比) · [性能实测](#与-sqlite-的性能对比) · [构建与验证](#构建与验证)

## 选择文件模式

| 需求 | NuGet 包 | 用法 |
| --- | --- | --- |
| 为应用新建本地数据库 | `PureDb` | 用 `SqlDatabase` 执行 SQL，用 `Database` 存储键值，或用 `PureDbConnection` 接入 ADO.NET。原生文件默认扩展名为 `.dbx`，支持加密和一致备份。 |
| 和 SQLite 工具交换数据 | `PureDb` | 用 `ExportSqlite` 导出标准 SQLite 文件，用 `ImportSqliteAsync` 把受支持的 SQLite 文件导入为新的原生库。 |
| 原地读写已有 SQLite 文件 | `PureDb.SqliteCompatibility` | 用 `SqliteCompatibility.Open` 或兼容包的 `SqliteConnection` 打开。文件保留标准 SQLite 格式，连接持有独占锁。 |

原生 SQL、KV 和 ADO.NET 在新建库时自动补齐 `.dbx`。例如 `new SqlDatabase("app")` 会创建 `app.dbx`。如果已有无扩展名的 `app`，则优先打开原文件，显式指定的 `.pdb` 或其他扩展名也保留。KV 与 SQL 各自使用独立的数据库文件。详见[使用指南](docs/USAGE.md)。

## 快速开始

用 .NET 10 SDK 创建一个控制台项目并安装核心包。已有 `net10.0` 项目可直接执行安装命令。

```bash
dotnet new console -n PureDbDemo -f net10.0
cd PureDbDemo
dotnet add package PureDb --version 1.2.0
```

把下面的代码保存为 `Program.cs`，运行 `dotnet run`。它会创建 `app.dbx`，写入一条记录，再按主键读出 JSON 字段。重复运行会更新同一行。

```csharp
using PureDb;

await using var db = new SqlDatabase("app");
await db.ExecuteAsync("""
    CREATE TABLE IF NOT EXISTS users (
        id INTEGER PRIMARY KEY,
        name TEXT NOT NULL,
        profile JSON NOT NULL
    );
    """);

await db.ExecuteAsync("""
    INSERT INTO users(id, name, profile) VALUES (@id, @name, @profile)
    ON CONFLICT(id) DO UPDATE SET name = excluded.name, profile = excluded.profile;
    """, new Dictionary<string, object?>
    {
        ["id"] = 1L,
        ["name"] = "Alice",
        ["profile"] = """{"age":25}"""
    });

var result = db.Query(
    "SELECT name, json_extract(profile, '$.age') FROM users WHERE id = @id",
    new Dictionary<string, object?> { ["id"] = 1L });
foreach (var row in result.Rows)
    Console.WriteLine($"{row[0]} 的年龄是 {row[1]}");
```

单列 `INTEGER PRIMARY KEY` 的取值为 0 至 2⁴⁰ − 1。原生库也支持表级复合主键，各键列必须非空。用 SQL 参数传值，需要为多条语句分别绑定参数并一起提交时，调用 `ExecuteTransactionAsync`。更多 JOIN、事务和 C# 标量函数示例见 [SQL 支持清单](docs/SQL-SUPPORT.md)与[用户函数](docs/USER-FUNCTIONS.md)。

## 常用操作

### 1.2.0 新增能力

- 原生库可用 `ALTER TABLE users ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1` 给已有记录和后续插入提供默认值。加列重写整表，受单笔事务大小限制。支持表级 `PRIMARY KEY(user_id, role_id)`，各分量非空。使用前升级所有客户端。[迁移与复合主键](docs/SQL-SUPPORT.md#原生复合主键与表结构迁移)
- 多个连接写同一个文件时，可在同一进程中共用一个 `PureDbWriterQueue`，排队后才开始事务。队列外写入仍可能引发版本冲突。[共享写入队列](docs/ADO.NET.md#共享写入队列)
- 从 [GitHub Release](https://github.com/donet-org-cn/PureDb/releases/tag/v1.2.0) 下载独立命令行工具。运行 `puredb tables app.dbx` 或 `puredb query app.dbx "SELECT * FROM users" --limit 10 --format json`，仅限已关闭的、未加密的原生库。[CLI 使用指南](docs/CLI.md)

### 键值读写

`Database.Get` 按 `Id` 查找，`Database.Query` 按二级整数键 `IndexKey` 取闭区间。`WriteAsync` 把一组变更作为一个事务提交。

```csharp
using PureDb;

await using var kv = new Database("cache");
await kv.WriteAsync([
    Mutation.Put(1, 100, "alpha"u8.ToArray()),
    Mutation.Put(2, 200, "beta"u8.ToArray())
]);

var record = kv.Get(1);
var range = kv.Query(100, 200, limit: 20);
Console.WriteLine($"记录 {record?.Id}，范围内有 {range.Count} 条记录");
```

### ADO.NET

运行完快速开始后，可用下面的独立示例打开同一个 `app.dbx`。提供程序支持参数、读取器、事务、保存点和 `DbProviderFactory`。

```csharp
using PureDb.AdoNet;

await using var connection = new PureDbConnection("Data Source=app");
await connection.OpenAsync();
await using var command = connection.CreateCommand();
command.CommandText = "SELECT name FROM users WHERE id = @id";

var id = command.CreateParameter();
id.ParameterName = "id";
id.Value = 1L;
command.Parameters.Add(id);
Console.WriteLine(await command.ExecuteScalarAsync());
```

原生 `Database` 和 `SqlDatabase` 默认独占，`PureDbConnection` 默认使用 `Shared`。多个进程同时访问同一库时，所有连接都须使用 `Shared`，写事务仍串行。显式事务遇到并发冲突时，应用需重试整个事务。默认的 `Full` 模式在确认提交前刷盘。`Buffered` 模式在写入交给系统缓存后确认，断电时最近确认的写入可能丢失。详见 [ADO.NET 指南](docs/ADO.NET.md)与[多进程和持久性](docs/USAGE.md#多进程和持久性)。

### 可选的 ORM 支持

`1.1.0` 提供可独立安装的 EF Core 10、FreeSql 和 SqlSugar 支持包。下面三个示例各自作为一个 .NET 10 控制台项目的 `Program.cs` 运行。安装对应包后，示例会创建原生 `.dbx` 文件，插入一条记录，再按生成的主键读回。[EF Core](#ef-core) · [FreeSql](#freesql) · [SqlSugar](#sqlsugar)

#### EF Core

使用 `UsePureDb` 配置 `DbContext`，用 `EnsureCreatedAsync` 初始化空库。[PureDb.EntityFrameworkCore](https://www.nuget.org/packages/PureDb.EntityFrameworkCore/1.1.0)

```bash
dotnet add package PureDb --version 1.2.0
dotnet add package PureDb.EntityFrameworkCore --version 1.1.0
```

```csharp
using Microsoft.EntityFrameworkCore;

var options = new DbContextOptionsBuilder<AppDb>()
    .UsePureDb("Data Source=ef-demo")
    .Options;
await using var db = new AppDb(options);
await db.Database.EnsureCreatedAsync();

var note = new Note { Title = "第一条记录" };
db.Notes.Add(note);
await db.SaveChangesAsync();
Console.WriteLine(await db.Notes.Where(n => n.Id == note.Id).Select(n => n.Title).SingleAsync());

sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Note> Notes => Set<Note>();
}

sealed class Note
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
}
```

#### FreeSql

通过 `FreeSqlBuilder.UsePureDb` 创建实例。调用 `SyncStructure` 初始化实体表。[PureDb.FreeSql](https://www.nuget.org/packages/PureDb.FreeSql/1.1.0)

```bash
dotnet add package PureDb --version 1.2.0
dotnet add package PureDb.FreeSql --version 1.1.0
```

```csharp
using FreeSql;
using FreeSql.DataAnnotations;
using PureDb.FreeSql;

using var db = new FreeSqlBuilder()
    .UsePureDb("Data Source=freesql-demo")
    .UseGenerateCommandParameterWithLambda(true)
    .Build();
db.CodeFirst.SyncStructure<Note>();

long id = await db.Insert(new Note { Title = "第一条记录" }).ExecuteIdentityAsync();
Console.WriteLine((await db.Select<Note>().Where(n => n.Id == id).ToListAsync()).Single().Title);

sealed class Note
{
    [Column(IsPrimary = true, IsIdentity = true)]
    public long Id { get; set; }
    public string Title { get; set; } = "";
}
```

#### SqlSugar

使用 `PureDbSugarClient` 打开原生库，调用 `InitTables` 初始化实体表。[PureDb.SqlSugar](https://www.nuget.org/packages/PureDb.SqlSugar/1.1.0)

```bash
dotnet add package PureDb --version 1.2.0
dotnet add package PureDb.SqlSugar --version 1.1.0
```

```csharp
using PureDb.SqlSugar;
using SqlSugar;

using var db = new PureDbSugarClient("Data Source=sugar-demo");
db.CodeFirst.InitTables<Note>();

long id = await db.Insertable(new Note { Title = "第一条记录" }).ExecuteReturnBigIdentityAsync();
Console.WriteLine((await db.Queryable<Note>().Where(n => n.Id == id).ToListAsync()).Single().Title);

sealed class Note
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
    public long Id { get; set; }
    public string Title { get; set; } = "";
}
```

#### 加密和高频查询

把 `DatabaseEncryption` 对象作为第二个参数传给 `UsePureDb(connectionString, encryption)` 或 `new PureDbSugarClient(connectionString, encryption)`，即可创建或打开加密的 `.dbx` 文件。[数据库加密](docs/ENCRYPTION.md)

普通 ORM 查询由各框架生成参数化 SQL。以 EF Core 示例的 `Notes` 表为例，可在已打开的 `PureDbConnection` 上调用 `ReadPrimaryKey("Notes", id, "Title")`，直接按键取列。固定查询可先调用 `PrepareQuery`，随后换参数重复执行。EF Core 可用 `EF.CompileQuery` 复用 LINQ 翻译，FreeSql 可用 `.WithConnection(connection)` 复用已打开的连接。[连接、事务与模型限制](docs/ORM.md)

Windows x64 热主键点查中，直查和预解析 SQL 分别为 0.197 和 0.228 µs/次。EF Core 编译查询从 8.747 降至 2.789 µs/次。FreeSql 复用已打开的连接后从 914.265 降至 23.351 µs/次。[全部路径、分配量和复现命令](docs/ORM.md#本机点查基准)

### 加密与单文件备份

把应用提供的口令放入 `PUREDB_PASSWORD` 环境变量即可运行示例。重开使用相同凭据，已有 32 字节密钥也可传给 `DatabaseEncryption.FromKey`。ADO.NET 通过连接的 `Encryption` 属性设置凭据。

```csharp
using PureDb;

var password = Environment.GetEnvironmentVariable("PUREDB_PASSWORD")
    ?? throw new InvalidOperationException("请先设置 PUREDB_PASSWORD");
var storage = new DatabaseOptions
{
    Encryption = DatabaseEncryption.FromPassword(password)
};

await using var db = new SqlDatabase("private", new SqlDatabaseOptions { Storage = storage });
await db.ExecuteAsync("CREATE TABLE IF NOT EXISTS notes(id INTEGER PRIMARY KEY, body TEXT)");
await db.ExecuteAsync("INSERT INTO notes VALUES (1, 'Hello PureDb') ON CONFLICT(id) DO NOTHING");
db.Backup($"private-backup-{Guid.NewGuid():N}.dbx");
```

原生加密采用 AES-256-GCM。上例生成的备份是一个可用相同凭据独立打开的密文文件。用 `BackupEncrypted` 可把现有明文库迁移到新的加密文件，或为密文库轮换密钥。普通工作库保留可重建索引，工作目录还可能有协调文件。标准 SQLite 文件保留其原有格式，从加密原生库执行 `ExportSqlite` 得到的是明文 SQLite 文件。详见[数据库加密](docs/ENCRYPTION.md)与[单文件实测](docs/NATIVE-STORAGE-PERFORMANCE.md)。

### SQLite 文件交换与原地读写

核心包可以导入和导出 SQLite 文件。只有调用下面的兼容入口原地访问文件时，才需要另装兼容包。

```bash
dotnet add package PureDb.SqliteCompatibility --version 1.2.0
```

以下示例用快速开始创建的 `app.dbx` 导出 `users.sqlite`，用兼容包原地更新一行，再导入成 `imported.dbx`。两个目标都须为新文件。

```csharp
using PureDb;
using PureDb.SqliteCompatibility;

using (var native = new SqlDatabase("app"))
    native.ExportSqlite("users.sqlite");

using (var sqlite = SqliteCompatibility.Open("users.sqlite", new()
{
    LinuxExclusiveProcess = OperatingSystem.IsLinux()
}))
{
    await sqlite.ExecuteAsync("UPDATE users SET name = @name WHERE id = @id",
        new Dictionary<string, object?> { ["name"] = "Alice Cooper", ["id"] = 1L });
}

await SqlDatabase.ImportSqliteAsync("users.sqlite", "imported");
using var imported = new SqlDatabase("imported");
Console.WriteLine(imported.Query("SELECT name FROM users WHERE id = 1").Rows[0][0]);
```

Windows 和 Linux 均支持此兼容入口。Linux 需在专用进程中启用 `LinuxExclusiveProcess`，且同一进程内不能用其他句柄打开该库。直接读取已有文件前，请确认其模式符合兼容清单并关闭其他连接。兼容包支持回滚日志子集，WAL、`WITHOUT ROWID`、FTS 和 SQLCipher 文件超出支持范围。详见 [SQLite 文件兼容指南](docs/SQLITE-COMPATIBILITY.md)。

#### 使用 ADO.NET 打开 SQLite 文件

运行上面的文件交换示例后，可以用同一个兼容包的 `SqliteConnection` 原地读取 `users.sqlite`。连接释放后，SQLite 工具可继续打开该文件。[PureDb.SqliteCompatibility](https://www.nuget.org/packages/PureDb.SqliteCompatibility/1.2.0)

```csharp
using PureDb.SqliteCompatibility;

await using var connection = new SqliteConnection("Data Source=users.sqlite")
{
    LinuxExclusiveProcess = OperatingSystem.IsLinux()
};
await connection.OpenAsync();
await using var command = connection.CreateCommand();
command.CommandText = "SELECT name FROM users WHERE id = @id";

var id = command.CreateParameter();
id.ParameterName = "id";
id.Value = 1L;
command.Parameters.Add(id);
Console.WriteLine(await command.ExecuteScalarAsync());
```

## 与 SQLite 的功能对比

| 能力 | PureDb 1.2.0 | 原版 SQLite |
| --- | --- | --- |
| 运行方式 | C# 和 .NET 10 实现，核心包随应用部署。验证了 Windows x64、Linux x64 和 Linux ARM64 的 Native AOT。 | C 内核。可在 .NET 中通过 Microsoft.Data.Sqlite 等提供程序使用。 |
| 文件与 KV | 原生 `.dbx` 使用带索引检查点的事务日志。独立 KV API 支持有符号 64 位 ID、整数二级键与 BLOB。 | SQLite 3 文件使用 B-tree 页面。KV 可用 SQL 表实现。 |
| 表结构和类型 | 原生单列整数主键或表级复合主键，严格的列类型。支持普通、唯一、复合及受支持的 JSON 路径索引。 | 支持更完整的类型亲和性、STRICT 表、复合主键、表达式索引和部分索引。 |
| SQL 查询 | 参数、INNER/LEFT/RIGHT/FULL/CROSS JOIN、子查询、CTE、分组、集合运算和窗口函数，分别有语法边界。 | 支持更完整的 SQL 语法、优化器和函数集。 |
| 约束与写入 | CHECK、外键、单分支 UPSERT、视图和行触发器。原生 ADO.NET 支持 `RETURNING` 返回列、字面量和参数。 | 支持多分支 UPSERT、`RETURNING`、较完整的触发器和外键配置。 |
| 额外语法与扩展 | 原生库支持加列和有限的重命名。`DROP COLUMN`、`ATTACH`、`PRAGMA`、FTS 和 RTree 超出当前支持范围。 | 支持这些语法，并可通过相应扩展使用 FTS5 和 RTree。 |
| JSON | JSON 文本、JSON5 输入、常用路径函数与 `json_each` / `json_tree`。原生 JSONB 采用 PJB1，可通过文本交换。 | 自带 JSON 函数与 SQLite JSONB 格式。 |
| 事务与多进程 | SQL 和 ADO.NET 支持事务、保存点及乐观 Serializable。原生 Shared 模式支持多进程，写入串行。 | 支持回滚日志和 WAL，WAL 允许读写并行，写事务同样串行。 |
| 磁盘加密与备份 | 原生 AES-256-GCM、已提交数据的一致备份、加密迁移和密钥轮换。`CompactAsync` 回收过期记录所占空间。 | 标准数据库为明文，加密可由 SEE 或 SQLCipher 等扩展提供。有在线备份 API、`VACUUM` 和 `integrity_check`。 |
| .NET API 和用户函数 | 内置 ADO.NET 和 C# 标量函数，有 EF Core 10、FreeSql 和 SqlSugar 支持包。查询结果会物化。 | .NET 接口随所选提供程序而定，原生 SQLite 提供标量、聚合和窗口函数扩展接口。 |
| SQLite 文件互操作 | 核心包支持受限模式的导入导出，兼容包支持八种页大小、UTF-8 与两种 UTF-16 编码，以及独占回滚日志模式。 | 使用 SQLite 自有文件格式与原生锁协议，包括 WAL。 |

[PureDb SQL 支持范围](docs/SQL-SUPPORT.md) · [SQLite SQL 文档](https://www.sqlite.org/lang.html) · [SQLite 扩展](https://www.sqlite.org/docs.html#extensions) · [SQLite JSON](https://www.sqlite.org/json1.html) · [SQLite WAL](https://www.sqlite.org/wal.html) · [SQLite 备份](https://www.sqlite.org/backup.html) · [Microsoft.Data.Sqlite](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/)

## 与 SQLite 的性能对比

### 1.2.0 主键分页 JOIN

按 [Issue #1](https://github.com/donet-org-cn/PureDb/issues/1) 的场景测量十万行订单，降序读取最近 50 条并关联用户名。Windows x64 上，直接 JOIN 从 **60.7837 ms 降到 0.0377 ms**，同机 SQLite 为 0.0282 ms。现在可以直接写 JOIN，缺失的关联行和右表过滤条件不会提前消耗分页名额。[SQL、分配量和预热对照](docs/JOIN-PERFORMANCE.md)

### 1.0.0 全面测试

比较 **PureDb 1.0.0** 和 **SQLite 3.54.1**。每个平台上，两种引擎在同一台机器轮换运行。全面对照共 41 项，取三轮每操作耗时的中位数，两者耗时之比小于 1.05 计为接近。SQLite 参考组使用 WAL，分别以 FULL 和 NORMAL 对照 PureDb 的 `Full` 和 `Buffered`。热查询在预热后计时。[完整报告和测试条件](docs/STABLE-PERFORMANCE.md)

| 平台 | PureDb 领先 | 接近 | SQLite 领先 |
| --- | ---: | ---: | ---: |
| Windows x64 | 34 | 2 | 5 |
| Linux ARM64（原生） | 24 | 0 | 17 |

以下是原生库的代表性场景，单位为 **µs/op**，耗时越低越好。

| 场景 | Windows PureDb | Windows SQLite | ARM64 PureDb | ARM64 SQLite |
| --- | ---: | ---: | ---: | ---: |
| SQL 主键读取完整行 | **0.190** | 2.460 | **0.429** | 2.256 |
| SQL 二级范围查询 20 行 | **1.442** | 8.314 | **2.796** | 10.898 |
| INNER JOIN | **0.588** | 5.703 | **1.182** | 6.865 |
| JSON 表达式索引查询 | **1.100** | 13.106 | **2.388** | 14.412 |
| Full 批量插入（每行） | **34.197** | 38.204 | 8.828 | **2.580** |
| Buffered 批量插入（每行） | **0.846** | 1.471 | 4.449 | **1.361** |
| Buffered 压缩 | 122,729.400 | **41,151.400** | 25,743.500 | **5,670.600** |
| 四进程原子更新 | 180.918 | **160.882** | 165.007 | **33.724** |

### 三项优化前后

优化前使用提交 `a74edf8`。这组为七轮耗时中位数，单位为 **ms**，降幅相对优化前的 PureDb。热主键范围测试在 10 万行库上查询 10,000 次，每次取 20 行。完整镜像使用一个事务给已有 SQLite 文件写入 1,000 行，SQLite 参考组使用 DELETE/FULL，双方都持独占锁。压缩后重开计量打开和首次取数的时间，压缩动作本身单独计时。[七轮原始数据与方法](docs/STABLE-PERFORMANCE.md#三项瓶颈与改动)

| 场景 | 平台 | 优化前 | PureDb 1.0.0 | SQLite | PureDb 耗时降幅 |
| --- | --- | ---: | ---: | ---: | ---: |
| 热主键范围查询 | Windows x64 | 77.785 | 20.866 | 41.112 | 73.2% |
| 热主键范围查询 | Linux ARM64 | 55.154 | 24.990 | 54.936 | 54.7% |
| SQLite 完整镜像批量插入 | Windows x64 | 326.146 | 209.182 | 179.760 | 35.9% |
| SQLite 完整镜像批量插入 | Linux ARM64 | 140.320 | 118.207 | 5.828 | 15.8% |
| 压缩后重开并首次读取 | Windows x64 | 1.274 | 1.010 | 0.947 | 20.7% |
| 压缩后重开并首次读取 | Linux ARM64 | 1.940 | 1.457 | 0.585 | 24.9% |

热范围读取复用同一数据页及校验结果。完整镜像按主键合并旧行和变更，合并连续 I/O。重开减少了文件句柄和索引读取。SQLite 在完整镜像批量写入、原生库压缩和四进程原子更新这些场景中耗时更短。

在独立进程的主键点查场景中，PureDb / SQLite 的驻留内存（RSS）在 Windows 上为 103.230 / 85.371 MiB，在 Linux ARM64 上为 131.648 / 117.367 MiB。报告还列出 CPU 时间、文件大小、ADO.NET、标准 SQLite 文件操作及加密的重开成本。[分项结果](docs/STABLE-PERFORMANCE.md)

<details>
<summary>预览版与候选版的历史数据</summary>

[rc.1 全面对照](docs/RC-PERFORMANCE.md) · [十万与百万行测试](docs/SCALE-PERFORMANCE.md) · [排序专项](docs/SORT-PERFORMANCE.md) · [AOT 体积与启动](docs/AOT-PERFORMANCE.md) · [早期内核优化](docs/OPTIMIZATION.md) · [实现与早期基准文章](docs/CNBLOGS-preview.3.md)

<!-- PERFORMANCE:START -->
<!-- PERFORMANCE:END -->

<!-- SORT:START -->
<!-- SORT:END -->

<!-- AOT:START -->
<!-- AOT:END -->

</details>

## 仓库结构

核心将 SQL 和 ADO.NET 接到同一存储接口，默认使用 PureDb 的事务日志、分页索引和热点缓存。兼容包复用 SQL 层，通过 SQLite B-tree 页面和回滚日志读写标准文件。

| 路径 | 内容 |
| --- | --- |
| [src/PureDb](src/PureDb) | KV、原生文件引擎、SQL、加密、ADO.NET 与 SQLite 导入导出。 |
| [src/PureDb.SqliteCompatibility](src/PureDb.SqliteCompatibility) | SQLite 文件原地读写和对应的 ADO.NET 连接。 |
| [src/PureDb.EntityFrameworkCore](src/PureDb.EntityFrameworkCore)、[src/PureDb.FreeSql](src/PureDb.FreeSql)、[src/PureDb.SqlSugar](src/PureDb.SqlSugar) | 可选的 ORM 接入包。 |
| [tests](tests) | SQL 差分、存储恢复、文件互操作、ORM 集成和 Native AOT 测试。 |
| [benchmarks](benchmarks) | 基准程序和原始结果。 |
| [docs](docs) | 使用指南、SQL 支持清单、兼容性与性能报告。 |

## 构建与验证

从源码构建使用仓库固定的 .NET SDK `10.0.404`。回归脚本使用 Python 3.12，并准备一份原版 SQLite 用于结果对照。

```bash
dotnet build PureDb.slnx -c Release
python scripts/prepare-sqlite.py
python scripts/test.py
python scripts/stable-evidence.py verify
```

1.0.0 在 Windows x64 和 Linux ARM64 上分别通过 175 个固定 SQL 用例、66 个文件互操作用例、134 条 SQL/JSON/JOIN 差分、160 条排序差分及 100 万次随机变更。Native AOT 回归还覆盖 Linux x64。[基准复现](docs/BENCHMARKS.md) · [1.0.0 平台实测](docs/STABLE-PERFORMANCE.md) · [打包和发布](docs/RELEASING.md)

项目采用 [MIT 许可](LICENSE)。部分实现的来源和版权声明见[第三方声明](THIRD-PARTY-NOTICES.md)。
