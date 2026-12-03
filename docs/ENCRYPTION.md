# 原生数据库加密

PureDb 1.0.0 的 KV、SQL 和 ADO.NET 可以将主文件、压缩临时文件和一致快照以原生密文格式保存。应用在每次打开时提供同一种凭据。文件头以 `PUREENC1` 开始，未启用加密的原生 v1 文件仍按原格式打开。

## 新建与重开

以下示例假定应用已从密钥库取得 32 字节的 `keyFromVault`。已有数据库重开时使用相同的密钥。第一次建库时随机生成密钥的应用需要在关闭前将密钥可靠地保存到自己的密钥库。

```csharp
using PureDb;
using PureDb.AdoNet;

var encryption = DatabaseEncryption.FromKey(keyFromVault);
var storage = new DatabaseOptions { Encryption = encryption };

await using (var kv = new Database("cache.dbx", storage))
{
    await kv.PutAsync(1, 0, new byte[] { 1, 2, 3 });
    kv.VerifyIntegrity();
    kv.Backup("cache-snapshot.dbx");
}

using (var db = new SqlDatabase("app.dbx", new() { Storage = storage }))
    await db.ExecuteAsync("CREATE TABLE IF NOT EXISTS notes(id INTEGER PRIMARY KEY, body TEXT)");

using var connection = new PureDbConnection("Data Source=app.dbx") { Encryption = encryption };
connection.Open();
```

口令使用 `DatabaseEncryption.FromPassword(password)`。每个新文件使用随机 128 位盐和 600,000 次 PBKDF2-HMAC-SHA256。口令派生发生在打开文件时，重复开关连接的应用应把这项成本计入启动延迟。二进制密钥使用 HKDF-SHA256。ADO.NET 在 `Open()` 前设置 `Encryption`，连接字符串可正常记录而不包含凭据。

## 备份、已有库加密和换密钥

`Backup` 保留当前格式和凭据。对密文库调用后，可用原凭据独立打开备份。操作持有一致快照，复制到临时文件，刷盘后发布。需要检查源数据时，先调用原生 KV 引擎的 `VerifyIntegrity()`。

`BackupEncrypted` 逐帧读取和校验已提交数据，以新的文件盐和指定凭据重新加密，目标须为新路径。明文库可据此迁移，已有密文库可用同一入口轮换密钥。SQL 数据库同样提供这两个方法。

```csharp
using (var source = new SqlDatabase("previous.pdb"))
    source.BackupEncrypted("protected.dbx", encryption);

var next = DatabaseEncryption.FromKey(nextKeyFromVault);
using (var source = new SqlDatabase("protected.dbx", new() { Storage = storage }))
    source.BackupEncrypted("rotated.dbx", next);
```

切换业务路径前，用新凭据重开并核对应用数据。原数据库和已有备份仍由各自原凭据打开，迁移前的明文副本仍按明文处理。丢失密钥或口令后无法恢复内容。

## 文件与性能

原生记录使用 AES-256-GCM，每次追加随机派生记录子密钥，记录头和每个至多 64 KiB 的块分别认证。读路径在交付对应内容前验证标签。压缩生成新的盐，进程中止后恢复到最后一个完整的已提交事务。可用 `VerifyIntegrity()` 校验整个已提交前缀。

密文库的索引在内存中维护，重开时重建。工作目录会有用于协调的 `.lock`，其中可含代次和提交位置。主文件大小、事务长度和访问时序仍可观察。原生 API 交给应用的查询结果和进程内缓存是明文。拥有旧快照的一方可回滚整个文件，防止回滚需要应用保管文件以外的可信版本记录。原生普通备份和密文备份均为一个数据文件。写入、读回、重开和备份的实测成本见[性能报告](STABLE-PERFORMANCE.md)。

## SQLite 文件兼容模式

`PureDb.SqliteCompatibility` 继续操作标准 SQLite 3 文件。标准格式没有数据库加密，SEE 和 SQLCipher 使用各自的扩展格式。兼容连接显式拒绝原生加密选项。将原生加密库调用 `ExportSqlite` 导出时，目标是可以被外部 SQLite 直接读取的**明文**文件。[SQLite SEE](https://www.sqlite.org/see/doc/trunk/www/readme.wiki) · [SQLCipher 文件设计](https://www.zetetic.net/sqlcipher/design/) · [Microsoft 对 SQLite 加密的说明](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/encryption)
