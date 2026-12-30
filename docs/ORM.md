# PureDb 的 ORM 集成

三个可选包面向 .NET 10，连接 PureDb 的原生 `.dbx` 文件。它们复用各 ORM 的 SQLite 方言生成 SQL，由 PureDb 的 ADO.NET 连接实际执行。应用可以用实体和表达式完成查询、增删改查及事务，无需手写 SQL，也无需安装原生 SQLite 运行库。

| 包 | 实测依赖 | 应用入口 |
| --- | --- | --- |
| [PureDb.EntityFrameworkCore](https://www.nuget.org/packages/PureDb.EntityFrameworkCore/1.1.0) | EF Core 10.0.15 | `DbContextOptionsBuilder.UsePureDb` |
| [PureDb.FreeSql](https://www.nuget.org/packages/PureDb.FreeSql/1.1.0) | FreeSql 3.5.312 | `FreeSqlBuilder.UsePureDb` |
| [PureDb.SqlSugar](https://www.nuget.org/packages/PureDb.SqlSugar/1.1.0) | SqlSugarCoreNoDrive 5.1.4.222 | `PureDbSugarClient` |

在应用项目中选择对应的适配包，并直接引用 1.2.0 核心以启用复合主键和分页 JOIN 优化。NuGet 会还原各 ORM 依赖。

```bash
dotnet add package PureDb --version 1.2.0
dotnet add package PureDb.EntityFrameworkCore --version 1.1.0
dotnet add package PureDb.FreeSql --version 1.1.0
dotnet add package PureDb.SqlSugar --version 1.1.0
```

## EF Core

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

可用 `EnsureCreated` 初始化空库。整数主键可由 PureDb 生成，也可由应用指定。常用 LINQ 谓词、分页、跟踪写入、并发令牌和事务通过实际库验证。已有库的结构迁移使用受支持的 PureDb DDL 或迁移到新的数据库文件。

## FreeSql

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

## SqlSugar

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

## 选择执行方式

区间查询、JOIN、分页和变更跟踪等操作可以继续用 ORM 的实体 API。ORM 生成参数化 SQL，PureDb 在同一个打开的连接上复用已解析的语句。EF Core 的 `EF.CompileQuery` 还可以缓存 LINQ 到命令的翻译。

```csharp
var readTitle = EF.CompileQuery((AppDb db, long id) =>
    db.Notes.Where(n => n.Id == id).Select(n => n.Title).Single());
Console.WriteLine(readTitle(db, note.Id));
```

热主键点查可直接使用 `ReadPrimaryKey`，按表和整数主键定位，只解码指定的列。固定的 SQL 查询可用 `PrepareQuery` 取得可重复执行的查询对象，每次绑定新参数而无需再按文本查找或解析语句。

```csharp
using PureDb;

using var db = new SqlDatabase("ef-demo");
var direct = db.ReadPrimaryKey("Notes", 1, "Title");
var prepared = db.PrepareQuery("SELECT Title FROM Notes WHERE Id = @id");
var fromSql = prepared.Execute(new Dictionary<string, object?> { ["id"] = 1L });
```

已打开的 `PureDbConnection` 也支持 `ReadPrimaryKey` 和 `PrepareQuery`。两种方式都沿用该连接当前的事务，可以读到已经执行但尚未提交的写入。返回结果为行投影，EF Core 的跟踪变更需要执行 `SaveChanges` 后才会被读取。通过连接准备的查询在该连接关闭时失效。

EF Core 可以用 `Database.OpenConnectionAsync()` 保持连接打开，再通过 `Database.GetDbConnection()` 取得它。SqlSugar 的连接可从 `db.Ado.Connection` 取得。FreeSql 默认通过连接工厂为各命令打开连接。重复查询可将同一个已打开的 `PureDbConnection` 传给 `.WithConnection(connection)`，在事务内使用 `.WithTransaction(transaction)`。

## 本机点查基准

Windows x64、Intel Core i7-12700、.NET 10.0.15，在同一份 1,024 行的未加密原生库中按整数主键取一列文本。预热后轮换五轮，表中为各轮的中位数。复用连接的路径每轮执行 20,000 次，逐次打开连接的 FreeSql 路径每轮执行 500 次。分配量只统计调用线程的托管堆。

| 查询方式 | 每次耗时 µs | 每次托管分配 B |
| --- | ---: | ---: |
| PureDb 主键直查 | 0.197 | 328 |
| PureDb 参数化 SQL | 0.246 | 304 |
| PureDb `PrepareQuery` | 0.228 | 304 |
| EF Core LINQ | 8.747 | 11,520 |
| EF Core `EF.CompileQuery` | 2.789 | 3,184 |
| FreeSql 复用连接 | 23.351 | 13,088 |
| FreeSql 每次打开连接 | 914.265 | 65,336 |
| SqlSugar `First` | 22.482 | 21,782 |

```bash
dotnet run --project tests/PureDb.OrmTests -c Release -- benchmark
```

## 配置和支持范围

- 这三个入口使用原生文件格式。新文件名省略扩展名时自动补齐 `.dbx`。数据库加密可通过各入口的可选 `DatabaseEncryption` 参数设置，凭据和连接字符串分开传入。
- 单列 `INTEGER PRIMARY KEY` 可以自动生成。核心库 1.2.0 起支持复合主键，须显式给出各分量，不能同时使用自增列。EF Core 可用 `HasKey(m => new { m.UserId, m.RoleId })`，FreeSql 对两个属性分别标注 `[Column(IsPrimary = true)]`，SqlSugar 分别标注 `[SugarColumn(IsPrimaryKey = true)]`。FreeSql 和 SqlSugar 可通过 Code First 初始化普通实体和显式索引，也可核对已存在的列、类型、主键及模型声明的索引。
- Code First 支持整数、布尔值、浮点数、文本、日期时间、GUID 和二进制等映射。使用数据库端默认值或 CHECK 约束的模型可通过 PureDb DDL 建表，然后直接使用实体 API。现有库自动迁移、DbFirst、分表、批量导入专用 API 和多租户超出本版的验证范围。
- 复杂表达式由 ORM 生成 SQL，支持情况取决于 PureDb 的 SQL 方言。`1.1.0` 中原生读写命令可以返回行，`RETURNING` 支持列、字面量和参数。Native AOT 的验证范围为核心和 SQLite 文件兼容库。[SQL 支持清单](https://github.com/donet-org-cn/PureDb/blob/main/docs/SQL-SUPPORT.md) · [原生数据库加密](https://github.com/donet-org-cn/PureDb/blob/main/docs/ENCRYPTION.md)
