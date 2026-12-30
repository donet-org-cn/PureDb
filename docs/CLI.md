# PureDb 只读命令行工具

从 [GitHub Releases](https://github.com/donet-org-cn/PureDb/releases/tag/v1.2.0) 选择 Windows x64、Linux x64 或 Linux ARM64 压缩包。解压后直接执行 `puredb.exe` 或 `./puredb`，无需另装 .NET 运行时。以下示例假定可执行文件已加入 PATH。

```sh
puredb info app.dbx --format json
puredb tables app.dbx
puredb schema app.dbx users
puredb query app.dbx "SELECT id, name FROM users ORDER BY id DESC LIMIT 10" --readonly --format json
puredb query app.dbx - --limit 20 --format csv < report.sql
```

## 文件和权限

- 仅支持已存在、未加密的原生 SQL 文件。请传入完整文件名。工具不创建源库、不接收密钥、不加载原生 SQLite。不要将密钥或敏感参数写到命令行。用 `-` 从标准输入读取查询。
- 先关闭使用该文件的程序，或对应用已完成的原生备份运行命令。工具以只读和独占共享模式打开源文件，遇到锁冲突会退出。Unix 文件锁属于协作机制，不能保障与忽略锁的程序并发访问。
- 工具把主文件复制到当前用户的临时目录，释放源文件后才由引擎打开副本。恢复、索引和锁文件只作用于临时目录。源目录无需写权限，原有旁文件不会被复用。临时磁盘需容纳整个文件和索引，启动成本随文件大小增长。正常结束会清除副本，强制杀死进程后可能残留 `puredb-inspect-*` 目录。
- `query` 始终只接受一条由引擎解析的 SELECT，可带只读 CTE。拒绝批次和写语句。默认上限 100 行，`--limit` 接受 1 到 100000，SQL 中更小的非负整数字面量 LIMIT 优先。上限约束输出行数，聚合、排序和中间结果仍可能占用大量资源。请只处理可信的数据库和 SQL。
- `schema` 展示可见列、类型、非空标志和主键顺序，0 表示该列不属于主键。此版本不提供在线备份、修复或压缩命令。

## 输出约定

标准输出只有结果，诊断写入标准错误。表格为默认格式。JSON 的 `columns` 和 `rows` 是并列数组，允许重名列。SQL 整数输出十进制字符串，避免大整数在 JavaScript 中丢失精度。有限浮点数为 JSON 数字，NULL 为 JSON null，BLOB 为带 `base64:` 前缀的字符串。表格和 CSV 使用 `\N` 表示 NULL，文本可能与标记重名。CSV 含标题行，字段中的双引号按 CSV 规则转义。

| 退出码 | 含义 |
| --- | --- |
| 0 | 成功 |
| 2 | 参数错误 |
| 3 | 文件、锁、格式或临时目录错误 |
| 4 | 无效语句、模式、数据或不支持的操作 |
