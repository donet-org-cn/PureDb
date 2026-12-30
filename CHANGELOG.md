# PureDb 变更记录

## 1.2.0

- [#1](https://github.com/donet-org-cn/PureDb/issues/1) 优化原生主键范围分页 JOIN，在连接和过滤后应用 OFFSET 与 LIMIT。Windows x64 十万行样例的中位耗时从 60.7837 ms 降到 0.0377 ms。自动主键分配也可从主索引尾部读取最大可见值。
- [#2](https://github.com/donet-org-cn/PureDb/issues/2) 新增进程内 `PureDbWriterQueue`，支持等待取消，保留事务版本验证，不重放应用回调。
- [#3](https://github.com/donet-org-cn/PureDb/issues/3) 原生 `ALTER TABLE` 支持加列和受限的表、列重命名。加列会重写整表，受单笔事务大小限制。
- [#4](https://github.com/donet-org-cn/PureDb/issues/4) 原生表支持复合主键、完整键 UPSERT、外键和 ORM 映射。使用这种表时请先升级所有客户端。SQLite 文件仍需单列整数主键。
- [#5](https://github.com/donet-org-cn/PureDb/issues/5) 提供 Windows x64、Linux x64 和 Linux ARM64 的独立 NativeAOT 工具，只读检查离线、未加密的原生 SQL 文件。[命令行用法](https://github.com/donet-org-cn/PureDb/blob/v1.2.0/docs/CLI.md)

安装 `PureDb 1.2.0` 即可使用新内核。已有 1.1.0 ORM 适配包的项目请直接引用这一核心版本。GitHub 附件包含同版适配包、兼容包和独立命令行程序。

## 1.1.0

- 增加独立的 EF Core 10、FreeSql 和 SqlSugar 集成包。使用各 ORM 的实体 API 操作原生 `.dbx`，可选文件加密，并支持常用查询、读写和事务。
- `ReadPrimaryKey` 直接访问原生整数主键。`PrepareQuery` 解析一次 SELECT 并复用其语法树，执行时使用当前模式和参数。
- 原生 ADO.NET 支持数据修改语句的 `RETURNING` 和原子读写批次，支持同一批次内读取 ORM 所需的生成主键和受影响行数。[ORM 接入和示例](docs/ORM.md)

## 1.0.0

- 新建原生数据库、备份和导入的原生目标默认使用 `.dbx`。旧 `.pdb` 和已有无扩展名文件可直接打开，SQLite 兼容模式保留指定的文件名。
- 发布验证使用 .NET SDK 10.0.404 和运行时 10.0.15。NativeAOT 测试随 SDK 选取对应的编译器补丁。[微软安全公告](https://github.com/advisories/GHSA-p3jp-9v83-76w9)
- 原生 KV、SQL 和 ADO.NET 支持 AES-256-GCM 文件加密。支持 32 字节密钥、口令、密文快照及备份换密钥。SQLite 兼容包继续读写标准 SQLite 文件。
- 优化主键范围投影、数据页校验复用和压缩后重开。完整镜像批量写入有序合并旧行与修改，合并相邻脏页，保留回滚日志和主文件持久化。
- SQLite 文件支持按缺失尾列的默认值读取旧行。原生日志完整性校验、恢复、跨表范围索引和大 BLOB 的改进及单文件实测见[存储报告](docs/NATIVE-STORAGE-PERFORMANCE.md)。本版的同机前后及 SQLite 对照见[性能报告](docs/STABLE-PERFORMANCE.md)。

## 1.0.0-rc.1（2026-10-27）

- 原生主键范围直接复用主索引，不再为主键查询扫描全表并生成重复的 `.sidx`。支持惰性倒序、主键覆盖投影及无 WHERE 的主键排序分页。
- 检查点流式写入并切换不可变基索引，释放已持久化增量字典；排序键按提交版本复用，顺序导入只做线性有序性验证。索引头现有空闲区加入受 CRC 保护的稀疏定位点，数据日志格式保持不变。
- 半开主键区间同时收紧上下界，UPDATE / DELETE 继续执行原有类型、约束、外键与触发器逻辑。小参数批量命令采用独立紧凑快照，保留参数和 BLOB 所有权边界。
- 压缩使用连续索引数组并同步生成检查点，减少重复的字典和关闭维护；大值直接读入复用帧，避免跨页中间副本。单独压缩与压缩加关闭分别报告。
- 补充 Int64 最小值、标量溢出提升、混合实数取余、NaN 到 NULL、通用 IS / IS DISTINCT FROM、布尔谓词、数值前缀与位运算；SQL 嵌套及表达式树深度设为 128，超限显式拒绝。
- 新增原生一致快照 Backup，支持打开期间备份、取消、拒绝覆盖、独立恢复，未提交 SQL 事务不进入备份。
- 增加检查点与压缩四个发布边界的进程强杀、稀疏定位点线性参考验证、双向旧版原生格式读回、百万次独立模型变更与并发读取、Linux EFBIG 部分写入恢复。
- 当前候选版的 41 项常规对照、十万 / 百万行、CPU、RSS、托管分配与文件占用分别记录真实胜负。没有将固定语料通过率称为整体 SQLite 兼容率，也没有宣称所有指标领先。
- 自动发布支持 preview、rc 和正式 SemVer 标签；正式版仍以发布就绪评估为准。本次以候选版提供，不将进程恢复测试当作完整断电认证。

## 1.0.0-preview.3（2026-10-27）

- 查询计划使用 AST 身份及上下文键缓存，避免每次递归计算语法树哈希；复用小整数装箱，全列投影采用顺序解码，JSON 派生计数缓存不可变规范化表达式。
- 检查点复用已排序的基础索引并合并增量；写入计数使用单次字典定位。保留日志 CRC、边界检查、事务与 BLOB 所有权校验。
- 密集主键采用按预算和已有行数限制的页目录，减少热点散列；稀疏键保持原路径。相同文本编码的查询不重复写线程状态，嵌套跨编码用户函数仍正确恢复。
- 新增常用 SQLite 标量函数、五类显式 CAST、惰性 IFNULL / IIF，以及可重开的 BLOB 默认值和保持 REAL 类别的持久表达式。
- 纯托管兼容包支持八种页大小、三种文本编码，以及受支持的复合索引、外键、默认值、CHECK、视图和行触发器；文本排序和文本/BLOB 转换遵循文件编码。
- 完整镜像回退也只记录实际覆盖/截断的旧页；新增跨引擎崩溃恢复、增长/截短、Unicode 边界和嵌套用户函数编码作用域验证。
- SQL 175 条固定公开语料和文件 64 组正向 profile 分别报告通过率；不宣称覆盖 SQLite 全部功能，WAL 等边界见支持清单。
- Windows x64 / Linux ARM64 以相同宿主和冻结内核分别重测前后、SQLite、CPU、RSS、文件与 ADO.NET；重新发布 Native AOT 体积和运行测试。完整结果及博客园文章见 docs。


2026-10-24：核心包和纯托管兼容包同步发布 `1.0.0-preview.2`。

- 修复 BLOB / JSON 表缓存容量过度估算导致的重复整表解码；不扩大默认预算，增加缓存复用、写后失效和关闭缓存回归。
- 核心与兼容库声明 IsAotCompatible；JSON 与目录使用源生成元数据，ADO.NET 类型与模式表通过实际 AOT 验证。
- 查询最终物化独立为小方法，已知结果长度时一次分配；保留函数求值及 BLOB 所有权语义。
- 新增实际 Native AOT 的 7 组功能及 230 条差分测试，Windows x64 / Linux ARM64 同时测量三轮查询、写入、CPU、RSS、部署体积及 21 次新进程启动。
- CI / 发布增加 Windows x64、Linux x64、Linux ARM64 AOT 门禁；发布前用实际 NuGet 包编译并运行 AOT。
- 更新 [AOT 对比](docs/AOT-PERFORMANCE.md)、[缓存配对报告](docs/CACHE-BUDGET-PERFORMANCE.md) 和全部最新完整对照，保留 SQLite 更好的项目。

- SQL / ADO.NET 连接级 C# 标量函数，支持固定数量重载、可变参数、NULL 和 BLOB 所有权隔离。
- 未注册函数时延迟分配注册表；强类型调用避免反射及逐行参数数组。
- 修复 ORDER BY 投影别名重复求值与 COALESCE 无用分支求值。
- 主库及兼容库中文 XML 文档、参数与返回值说明、统一代码格式。
- CI 增加源码文档检查、格式检查及 NuGet 中文 XML 文件校验。
- 小分页非索引排序使用有界堆，纯列查询延迟投影，表达式查询复用被淘汰候选的投影与排序键数组；保留稳定顺序和用户函数求值语义。
- 整数对整数比较直接处理，跳过不必要的 JSON 解包和 SQL 存储类别判断，混合数值比较保留原语义。
- 增加 160 条 SQLite 排序差分查询、并发与语义验证，以及 Windows / Linux 优化前后、CPU 时间和托管分配专项报告。

- 补齐普通及受控递归 CTE、WITH 增删改、派生表、标量 / IN / EXISTS 及相关子查询、UNION / UNION ALL / INTERSECT / EXCEPT。
- 增加排名、偏移、取值及聚合窗口，ROWS / RANGE / GROUPS、EXCLUDE、命名窗口及分组后窗口；聚合帧使用前缀统计及区间树。
- 增加复合索引定义、唯一性、左前缀和范围二分定位、多列升降序及反向扫描；索引数据按版本惰性构建，尚非分页增量复合 B-tree。
- 增加持久化外键、五种引用动作及延迟检查、视图、BEFORE / AFTER / INSTEAD OF 行触发器和原子撤销。
- 增加 SQL BEGIN / COMMIT / END / ROLLBACK 和嵌套 SAVEPOINT / ROLLBACK TO / RELEASE，ADO.NET 保存点、DDL 回滚；普通语句失败保留事务以便修正。
- 增加 JSON5 输入、json_valid 标志 2、json_each / json_tree 及左侧相关 JSON 连接。
- 新增 [SQL 支持与不支持清单](docs/SQL-SUPPORT.md)；新增模式尚未接入 SQLite 文件格式，兼容后端及导出显式拒绝，验证拒绝后原文件不变。
- 扩展状态按需分配，保留普通查询快路径；保存点记录增量撤销，外键主键检查直接查索引，事务内缓存父键及索引绑定。

- CHECK 列级及表级约束，支持重开恢复、SQL / ADO.NET 原子事务及函数替换后的重新绑定；兼容 SQLite 模式显式拒绝 CHECK 持久化。
- UPSERT 单分支 DO NOTHING / DO UPDATE、excluded 引用及过滤条件，复用事务唯一映射，保留触发器、外键与约束失败回滚。
- Shared 同代次日志只追赶新增尾部，池化缓冲区及独立随机读句柄避免文件头预读；保留完整 CRC、边界检查及故障回退，按用户批准方案验证。
- 排序改用紧凑二叉堆、内联整数比较，只为最终返回行投影与复制 BLOB；JSON 完整树改为弱引用，保留两个常用标量路径。
- Windows x64 / Linux ARM64 使用相同构建重测完整增删改查、CPU、RSS、文件及 ADO.NET；只保留最新对照。

完整 SQLite SQL、类型亲和性、锁协议、通用去相关优化和分页增量复合索引仍未实现；CPU、内存及性能未全面领先。

# 1.0.0-preview.1

首个公开预览版。

- 纯 .NET 10 原生文件数据库，KV 与 SQL API。
- SQL 子集、JOIN、JSON / JSONB、参数化查询、批量操作及版本化查询缓存。
- 分页检查点、持久整数索引、CRC32、事务日志恢复、分组刷盘与 Shared 多进程访问。
- 内置 ADO.NET 提供程序和乐观 Serializable 事务。
- 独立、可选的纯 .NET SQLite 文件兼容包，支持范围见兼容文档。
- Windows x64 / Linux ARM64 测试、最新 SQLite 对比证据、GitHub Actions 自动预览发布。

当前性能、CPU、内存未全面超过 SQLite；完整 SQL、WAL 兼容及兼容包的通用增量写入尚未实现。
