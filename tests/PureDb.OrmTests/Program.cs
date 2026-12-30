using System.Data;
using System.Data.Common;
using FreeSql;
using Microsoft.EntityFrameworkCore;
using PureDb;
using PureDb.AdoNet;
using PureDb.FreeSql;
using PureDb.SqlSugar;
using SqlSugar;

using var directory = new TestFiles();
if (args is ["benchmark"])
{
    await ReadBenchmark.Run(directory.File("benchmark"));
    return;
}
var encryption = DatabaseEncryption.FromKey(Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());
const string initialName = "钟 O'Neil";
const string updatedName = "已修改";

if (args.Length == 0 || args.Contains("ef"))
{
    await CheckEf(directory.File("ef"), encryption);
    Console.WriteLine("PASS EF Core Code First, LINQ, tracked writes, generated IDs, concurrency tokens and rollback");
}
if (args.Length == 0 || args.Contains("freesql"))
{
    await CheckFreeSql(directory.File("freesql"), encryption);
    Console.WriteLine("PASS FreeSql Code First, expression predicates, parameterized writes, generated IDs and rollback");
}
if (args.Length == 0 || args.Contains("sqlsugar"))
{
    await CheckSqlSugar(directory.File("sugar"), encryption);
    Console.WriteLine("PASS SqlSugar Code First, Queryable, CRUD, DataTable, generated IDs and rollback");
}
if (args.Length == 0 || args.Contains("core"))
{
    await CheckCore(directory.File("core"));
    Console.WriteLine("PASS direct and prepared reads, native RETURNING, mixed-command atomicity and declared constraints");
}

static async Task CheckEf(string file, DatabaseEncryption encryption)
{
    var options = new DbContextOptionsBuilder<OrmContext>().UsePureDb(Connection(file), encryption).Options;
    await using var db = new OrmContext(options);
    Check(!await db.Database.CanConnectAsync() && !File.Exists(file + ".dbx"), "EF CanConnect before creation");
    Check(await db.Database.EnsureCreatedAsync() && !await db.Database.EnsureCreatedAsync(), "EF EnsureCreated");
    Check(await db.Database.CanConnectAsync(), "EF CanConnect with the correct key");
    db.Add(new Membership { UserId = 1, RoleId = 2 });
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    Check(await db.FindAsync<Membership>(1L, 2L) is not null, "EF composite key");
    var wrongKey = new DbContextOptionsBuilder<OrmContext>().UsePureDb(Connection(file), DatabaseEncryption.FromKey(new byte[32])).Options;
    await using (var wrong = new OrmContext(wrongKey))
        Check(!await wrong.Database.CanConnectAsync(), "EF CanConnect must validate the encryption key");
    var row = new OrmRow { Name = initialName, Score = null, Payload = [1, 2, 3] };
    db.Rows.Add(row);
    Check(await db.SaveChangesAsync() == 1 && row.Id > 0, "EF insert/generated id");
    long id = row.Id;
    db.ChangeTracker.Clear();
    var compiled = EF.CompileQuery((OrmContext context, long key) => context.Rows.AsNoTracking().Single(r => r.Id == key));
    var read = compiled(db, id);
    Check(read.Name == initialName && read.Score is null && read.Payload.SequenceEqual(new byte[] { 1, 2, 3 }), "EF compiled query and materialization");
    Check(await db.Rows.Where(r => r.Name == initialName).OrderBy(r => r.Id).Skip(0).Take(1).CountAsync() == 1, "EF filter and page");
    Check(await db.Rows.Join(db.Rows, a => a.Id, b => b.Id, (a, b) => new { a.Id, b.Name }).Where(r => r.Id >= id).Select(r => r.Name)
        .SingleAsync() == initialName, "EF join and range");

    await using (var stale = new OrmContext(options))
    {
        Check(!ReferenceEquals(db.Database.GetDbConnection(), stale.Database.GetDbConnection()), "EF context connections must be independent");
        var old = await stale.Rows.SingleAsync();
        row = await db.Rows.SingleAsync();
        row.Name = updatedName;
        row.Score = 7;
        Check(await db.SaveChangesAsync() == 1, "EF update");
        old.Score = 9;
        await Reject<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
    }
    await using (var tx = await db.Database.BeginTransactionAsync())
    {
        var pending = new OrmRow { Name = "rollback", Payload = [] };
        db.Rows.Add(pending);
        await db.SaveChangesAsync();
        var sameConnection = (PureDbConnection)db.Database.GetDbConnection();
        Check(sameConnection.ReadPrimaryKey("items", pending.Id, "Name").Rows.Single()[0] as string == "rollback",
            "EF direct read must see its active transaction");
        var prepared = sameConnection.PrepareQuery("SELECT Name FROM items WHERE Id = @id");
        Check(prepared.Execute(new Dictionary<string, object?> { ["id"] = pending.Id }).Rows.Single()[0] as string == "rollback",
            "EF prepared read must see its active transaction");
        await tx.RollbackAsync();
    }
    db.ChangeTracker.Clear();
    Check(await db.Rows.CountAsync() == 1, "EF rollback");
    VerifyNative(file, encryption, id, updatedName, 7L);
    await CheckUniqueName(file, encryption);
    db.Rows.Remove(await db.Rows.SingleAsync());
    Check(await db.SaveChangesAsync() == 1 && !await db.Rows.AnyAsync(), "EF delete");
}

static async Task CheckFreeSql(string file, DatabaseEncryption encryption)
{
    string connectionString = Connection(file);
    using var db = new FreeSqlBuilder().UsePureDb(connectionString, encryption).UseGenerateCommandParameterWithLambda(true).Build();
    db.CodeFirst.SyncStructure<OrmRow>();
    db.CodeFirst.SyncStructure<OrmRow>();
    db.CodeFirst.SyncStructure<Membership>();
    db.CodeFirst.SyncStructure<Membership>();
    await db.Insert(new Membership { UserId = 1, RoleId = 2 }).ExecuteAffrowsAsync();
    Check(await db.Select<Membership>().Where(m => m.UserId == 1 && m.RoleId == 2).AnyAsync(), "FreeSql composite key");
    long id = await db.Insert(new OrmRow { Name = initialName, Payload = [1, 2, 3] }).ExecuteIdentityAsync();
    Check(id > 0, "FreeSql generated id");
    var row = (await db.Select<OrmRow>().Where(r => r.Id == id && r.Name == initialName).OrderBy(r => r.Id).Limit(1).ToListAsync()).Single();
    Check(row.Id == id && row.Score is null && row.Payload.SequenceEqual(new byte[] { 1, 2, 3 }), "FreeSql materialization/parameters/page");
    Check((await db.Select<OrmRow, OrmRow>().InnerJoin((a, b) => a.Id == b.Id).Where((a, b) => a.Id >= id)
        .ToListAsync((a, b) => b.Name)).Single() == initialName, "FreeSql join and range");
    Check(await db.Update<OrmRow>().Set(r => r.Name, updatedName).Set(r => r.Score, 7).Where(r => r.Id == id).ExecuteAffrowsAsync() == 1, "FreeSql update");
    await using (var same = new PureDbConnection(connectionString) { Encryption = encryption })
    {
        await same.OpenAsync();
        Check(await db.Select<OrmRow>().WithConnection(same).Where(r => r.Id == id).CountAsync() == 1 && same.State == ConnectionState.Open,
            "FreeSql must reuse an explicitly open connection");
        await using var tx = await same.BeginTransactionAsync();
        long pendingId = await db.Insert(new OrmRow { Name = "rollback", Payload = [] }).WithTransaction(tx).ExecuteIdentityAsync();
        Check(same.ReadPrimaryKey("items", pendingId, "Name").Rows.Single()[0] as string == "rollback", "FreeSql transaction visibility");
        await tx.RollbackAsync();
    }
    Check(await db.Select<OrmRow>().CountAsync() == 1, "FreeSql rollback");
    VerifyNative(file, encryption, id, updatedName, 7L);
    await CheckUniqueName(file, encryption);
    Check(await db.Delete<OrmRow>().Where(r => r.Id == id).ExecuteAffrowsAsync() == 1 && await db.Select<OrmRow>().CountAsync() == 0, "FreeSql delete");
}

static async Task CheckSqlSugar(string file, DatabaseEncryption encryption)
{
    using var db = new PureDbSugarClient(Connection(file), encryption);
    db.CodeFirst.InitTables<OrmRow>();
    db.CodeFirst.InitTables<OrmRow>();
    db.CodeFirst.InitTables<Membership>();
    db.CodeFirst.InitTables<Membership>();
    await db.Insertable(new Membership { UserId = 1, RoleId = 2 }).ExecuteCommandAsync();
    Check(await db.Queryable<Membership>().Where(m => m.UserId == 1 && m.RoleId == 2).AnyAsync(), "SqlSugar composite key");
    long id = await db.Insertable(new OrmRow { Name = initialName, Payload = [1, 2, 3] }).ExecuteReturnBigIdentityAsync();
    Check(id > 0, "SqlSugar generated id");
    var row = (await db.Queryable<OrmRow>().Where(r => r.Id == id && r.Name == initialName).OrderBy(r => r.Id).ToPageListAsync(1, 1)).Single();
    Check(row.Payload.SequenceEqual(new byte[] { 1, 2, 3 }) && row.Score is null, "SqlSugar materialization/parameters/page");
    Check(await db.Queryable<OrmRow>().Where(r => r.Id == id).Select(r => r.Name).FirstAsync() == initialName, "SqlSugar first without an explicit order");
    Check((await db.Queryable<OrmRow, OrmRow>((a, b) => new JoinQueryInfos(JoinType.Inner, a.Id == b.Id)).Where((a, b) => a.Id >= id)
        .Select((a, b) => b.Name).ToListAsync()).Single() == initialName, "SqlSugar join and range");
    Check(await db.Updateable<OrmRow>().SetColumns(r => r.Name == updatedName).SetColumns(r => r.Score == 7).Where(r => r.Id == id).ExecuteCommandAsync() == 1,
        "SqlSugar update");
    Check(db.Ado.GetDataTable("SELECT Name FROM items").Rows[0][0] as string == updatedName, "SqlSugar DataTable");
    db.Ado.BeginTran();
    long pendingId = await db.Insertable(new OrmRow { Name = "rollback", Payload = [] }).ExecuteReturnBigIdentityAsync();
    Check(((PureDbConnection)db.Ado.Connection).ReadPrimaryKey("items", pendingId, "Name").Rows.Single()[0] as string == "rollback",
        "SqlSugar transaction visibility");
    db.Ado.RollbackTran();
    Check(await db.Queryable<OrmRow>().CountAsync() == 1, "SqlSugar rollback");
    VerifyNative(file, encryption, id, updatedName, 7L);
    await CheckUniqueName(file, encryption);
    Check(await db.Deleteable<OrmRow>().Where(r => r.Id == id).ExecuteCommandAsync() == 1 && await db.Queryable<OrmRow>().CountAsync() == 0,
        "SqlSugar delete");
    using var other = new PureDbSugarClient(Connection(file), encryption, autoCloseConnection: true);
    Check(await other.Queryable<OrmRow>().CountAsync() == 0, "SqlSugar connection per client");
}

static async Task CheckCore(string file)
{
    using var connection = new PureDbConnection(Connection(file));
    await connection.OpenAsync();
    using var command = connection.CreateCommand();
    command.CommandText = "CREATE TABLE t(id INTEGER PRIMARY KEY, value BLOB NOT NULL, score INTEGER CHECK(score >= 0))";
    await command.ExecuteNonQueryAsync();

    command.CommandText = "INSERT INTO t(value, score) VALUES(X'0102', 10), (X'04', NULL) RETURNING id, value AS data, score";
    await using (var reader = await command.ExecuteReaderAsync())
    {
        Check(reader.RecordsAffected == 2 && reader.GetName(1) == "data", "RETURNING count/alias");
        Check(await reader.ReadAsync() && reader.GetInt64(0) == 1, "RETURNING first row");
        ((byte[])reader.GetValue(1))[0] = 99;
        Check(await reader.ReadAsync() && reader.GetInt64(0) == 2 && reader.IsDBNull(2), "RETURNING second row");
    }
    command.CommandText = "UPDATE t SET score=20 WHERE id=99 RETURNING 1";
    await using (var reader = await command.ExecuteReaderAsync())
        Check(reader.RecordsAffected == 0 && reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(long) && !await reader.ReadAsync(), "RETURNING missing row");

    command.CommandText = "INSERT INTO t(value,score) VALUES(X'FF',-1); SELECT last_insert_rowid()";
    await Reject<SqlException>(() => command.ExecuteScalarAsync());
    command.CommandText = "INSERT INTO t(value,score) VALUES(X'03',30); CREATE INDEX ix_score ON t(score); SELECT last_insert_rowid(); SELECT changes()";
    await using (var reader = await command.ExecuteReaderAsync())
    {
        Check(await reader.ReadAsync() && reader.GetInt64(0) == 3, "mixed reader identity");
        Check(await reader.NextResultAsync() && await reader.ReadAsync() && reader.GetInt64(0) == 1, "mixed reader changes");
    }
    command.CommandText = "UPDATE t SET score=11 WHERE id=1 RETURNING score; SELECT name FROM nonexistent";
    await Reject<SqlException>(() => command.ExecuteReaderAsync());
    Check((long?)connection.ReadPrimaryKey("t", 1, "score").Rows[0][0] == 10L, "reader batch rollback on late binding failure");
    command.CommandText = "INSERT INTO t(value) VALUES (X'00') RETURNING id";
    await Reject<NotSupportedException>(() => command.ExecuteReaderAsync(CommandBehavior.SchemaOnly));

    using (var tx = connection.BeginTransaction())
    {
        command.Transaction = tx;
        command.CommandText = "UPDATE t SET score=7 WHERE id=1 RETURNING score; INSERT INTO t(value,score) VALUES(NULL,8)";
        await Reject<SqlException>(() => command.ExecuteReaderAsync());
        Check((long?)connection.ReadPrimaryKey("t", 1, "score").Rows[0][0] == 10L, "failed reader batch rolls back in explicit transaction");
        command.CommandText = "DELETE FROM t WHERE id=3 RETURNING score";
        Check((long?)await command.ExecuteScalarAsync() == 30L && connection.ReadPrimaryKey("t", 3).Rows.Count == 0,
            "RETURNING delete and direct staged read");
        tx.Rollback();
    }
    Check(connection.ReadPrimaryKey("t", 3).Rows.Count == 1, "direct lookup after rollback");
    command.Transaction = null;
    using (var cancellation = new CancellationTokenSource())
    {
        connection.CreateFunction("cancel_after_admission", () => { cancellation.Cancel(); return 42L; });
        command.CommandText = "UPDATE t SET score=cancel_after_admission() WHERE id=3 RETURNING score";
        Check((long?)await command.ExecuteScalarAsync(cancellation.Token) == 42L && cancellation.IsCancellationRequested,
            "scalar acknowledges a committed write after cancellation");
    }
    var bound = connection.PrepareQuery("SELECT score FROM t WHERE id = 3");
    connection.Close();
    await Reject<InvalidOperationException>(() => Task.FromResult(bound.Execute()));

    using var db = new SqlDatabase(file);
    const string clockOrder = "SELECT id FROM t WHERE id >= 1 ORDER BY DATETIME('now') LIMIT 1";
    Check(db.Query(clockOrder).Plan.StartsWith("PersistentIndexRangeSeek", StringComparison.Ordinal), "constant ordering retains the primary index");
    int functionCalls = 0;
    db.CreateFunction<string, int>("DATETIME", _ => ++functionCalls);
    Check((long?)db.Query(clockOrder).Rows.Single()[0] == 1L && functionCalls > 0, "registered functions retain their ordering semantics");
    var plan = db.PrepareQuery("SELECT value, score FROM t WHERE id=@id");
    for (int id = 1; id <= 3; id++)
    {
        var parsed = plan.Execute(new Dictionary<string, object?> { ["id"] = id }).Rows.Single();
        var direct = db.ReadPrimaryKey("t", id, "value", "score");
        Check(direct.Plan == "DirectPrimaryKeySeek" && ((byte[])parsed[0]!).SequenceEqual((byte[])direct.Rows[0][0]!) &&
            Equals(parsed[1], direct.Rows[0][1]), "direct vs prepared projection");
    }
    Check(((byte[])db.ReadPrimaryKey("t", 1, "value").Rows[0][0]!)[0] == 1, "RETURNING BLOB isolation");
}

static async Task CheckUniqueName(string file, DatabaseEncryption encryption)
{
    using var db = new SqlDatabase(file, new() { Storage = new() { Access = DatabaseAccess.Shared, Encryption = encryption } });
    await Reject<SqlException>(() => db.ExecuteAsync("INSERT INTO items(Name,Payload) VALUES(@name,X'')",
        new Dictionary<string, object?> { ["name"] = updatedName }).AsTask());
    Check((long?)db.Query("SELECT COUNT(*) FROM items").Rows.Single()[0] == 1, "declared unique index must be enforced");
}

static void VerifyNative(string file, DatabaseEncryption encryption, long id, string name, long score)
{
    using var db = new SqlDatabase(file, new() { Storage = new() { Access = DatabaseAccess.Shared, Encryption = encryption } });
    var row = db.ReadPrimaryKey("items", id, "Name", "Score").Rows.Single();
    Check((string?)row[0] == name && (long?)row[1] == score, "native readback of ORM changes");
    using var stream = File.Open(file + ".dbx", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    Span<byte> header = stackalloc byte[8];
    stream.ReadExactly(header);
    Check(header.SequenceEqual("PUREENC1"u8), "native encrypted .dbx format");
}

static string Connection(string file) => new DbConnectionStringBuilder
{
    ["Data Source"] = file,
    ["Access"] = "Shared"
}.ConnectionString;

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try
    {
        await action();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}

static void Check(bool condition, string reason)
{
    if (!condition)
        throw new InvalidOperationException(reason);
}

[FreeSql.DataAnnotations.Table(Name = "items")]
[FreeSql.DataAnnotations.Index("ix_{TableName}_name", nameof(Name), true)]
[SugarTable("items")]
[SugarIndex("ix_items_name", nameof(Name), OrderByType.Asc, true)]
sealed class OrmRow
{
    [FreeSql.DataAnnotations.Column(IsPrimary = true, IsIdentity = true)]
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
    public long Id { get; set; }

    [FreeSql.DataAnnotations.Column(IsNullable = false)]
    [SugarColumn(IsNullable = false)]
    public string Name { get; set; } = "";

    [FreeSql.DataAnnotations.Column(IsNullable = true)]
    [SugarColumn(IsNullable = true)]
    public int? Score { get; set; }

    [FreeSql.DataAnnotations.Column(IsNullable = false)]
    [SugarColumn(IsNullable = false)]
    public byte[] Payload { get; set; } = [];
}

sealed class Membership
{
    [FreeSql.DataAnnotations.Column(IsPrimary = true)]
    [SugarColumn(IsPrimaryKey = true)]
    public long UserId { get; set; }

    [FreeSql.DataAnnotations.Column(IsPrimary = true)]
    [SugarColumn(IsPrimaryKey = true)]
    public long RoleId { get; set; }
}

sealed class OrmContext(DbContextOptions<OrmContext> options) : DbContext(options)
{
    public DbSet<OrmRow> Rows => Set<OrmRow>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        var entity = builder.Entity<OrmRow>();
        builder.Entity<Membership>().HasKey(m => new { m.UserId, m.RoleId });
        entity.ToTable("items");
        entity.HasIndex(row => row.Name).IsUnique();
        entity.Property(row => row.Name).IsConcurrencyToken();
    }
}

sealed class TestFiles : IDisposable
{
    private readonly DirectoryInfo _temporary = Directory.CreateTempSubdirectory("puredb-orm-");
    public string File(string name) => Path.Combine(_temporary.FullName, name);
    public void Dispose() => _temporary.Delete(recursive: true);
}
