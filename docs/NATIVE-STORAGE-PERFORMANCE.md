# 原生工作库、单文件备份与性能

PureDb 的原生事务记录都在 `.pdb` 主文件中。工作库保留 `.pidx` 主键检查点、按需创建的 `.sidx-*` 范围索引，以及用于多进程协调的 `.lock`。备份或分发只需要一个文件。对已打开的 `Database` 或 `SqlDatabase` 调用 `db.Backup("copy.pdb")`，即可取得一致的已提交副本。首次打开这个副本会自动恢复主索引，首次使用整数范围索引时会按需重建。

## 单文件实测

两个实验都使用相同的 10 万行 SQL 数据，每行含 256 字节 BLOB，并有一个整数二级索引。第一个实验比较保留两个索引文件与仅复制已关闭主文件的首次访问。每轮都从原始样本重新复制，核对查询返回的 20 个主键、顺序、索引键及完整 BLOB。

| 从同一已关闭库复制 | 打开旧版（ms） | 打开本版（ms） | 首查旧版（ms） | 首查本版（ms） |
| --- | ---: | ---: | ---: | ---: |
| 有主索引和范围索引 | 10.94 | 10.25 | 4.88 | 4.61 |
| 仅 `.pdb` 主文件 | 22.15 | 18.51 | 175.56 | 137.05 |

本版仅带主文件时，首次范围查询耗时为保留索引时的 29.7 倍。这个耗时单独记录，不含打开数据库，也不含关闭时保存检查点。

第二个实验将相同的主索引、二级索引和位置标记追加到 v1 主文件。每一轮更新同一行并生成一次检查点。实验逐字节校验内嵌页，可从记录的偏移直接定位这些页，并验证单独备份的主文件可恢复最后一次写入。外置布局替换上一次的检查点，追加布局保留历代索引，直到压缩。测量覆盖磁盘占用、日志完整性校验和带刷盘的备份。该原型用于评估追加完整检查点的成本，未纳入运行时，也未测量新的内嵌索引读取器或原地回收索引页的设计。

| 同一主文件和两个完整索引 | 独立索引 | 追加内嵌索引 |
| --- | ---: | ---: |
| 第 1 次检查点后的总占用（MiB） | 35.07 | 35.07 |
| 第 8 次检查点后的总占用（MiB） | 35.07 | 78.28 |
| 第 8 次后的全日志校验（ms） | 6.88 | 16.43 |
| 第 8 次后的单文件备份（ms） | 278.69 | 653.55 |

连续八次检查点后，追加布局占用 2.23 倍的空间。外置布局备份时只复制已提交的主文件，两种布局得到的备份都通过了独立重开和读回验证。因此保留工作库现有布局，单文件用于备份和交付。

## 优化与兼容性

- 日志恢复、共享写入追赶和 `VerifyIntegrity()` 共用分块扫描。跨窗口的大帧可复用缓冲，逐帧保留 CRC 和结构校验。完整性检查使用定位读取，截去未提交尾部的操作只在恢复时执行。打开有效检查点时直接从现有句柄读取文件时间，已追平的日志跳过扫描。
- 读取超过页缓存预算的 BLOB 时，直接读取到调用方拥有的数组。建立整数范围索引时，连续记录合并读取并逐条校验。已打开索引可跨其他表的写入复用，目标表、模式或数据文件代次改变时仍会重新验证。
- SQLite 文件后端和离线导入都能读取 `ALTER TABLE ... ADD COLUMN` 前写入的短行。缺失尾列按支持的字面量默认值补齐，显式写入的 NULL 得到保留。修复了遇到不支持的行类型后，再查同一主键可能返回上一行缓存值的问题。新增回归用 SQLite 生成源库，并用 SQLite 读回写入结果。[SQLite 记录格式](https://www.sqlite.org/fileformat2.html#record_format)

Windows 回归通过了进程强杀、事务尾部截断、并发校验和 10 万次压力操作，还通过了 SQLite 3.54.1 的 66 个文件互操作用例、175 个额外 SQL 对照用例、298 个扩展查询、160 个排序查询和 134 个 SQL、JSON、JOIN 对照查询。原生 v1 基本 KV 和 SQL 数据也完成双向互读，基线和本版各自写入 2 万条 KV、2,000 行 SQL，再由另一版本按惰性与完整校验方式打开并读回。

另行发布了 Windows x64 的 NativeAOT 程序，实际运行通过 7 组功能和 298 个 SQLite 对照查询。关闭 .NET 硬件指令加速后，软件 CRC 在 16 字节至 1 MiB 的六种输入长度上通过独立逐位算法校验，本版也成功读取基线产生的原生库。

Windows 自带的 SQLite 3.53.4 通过了相同的 11 组托管文件兼容测试和 66 个文件互操作用例。另用 Python 的 SQLite 3.49.1 创建 UTF-8、UTF-16LE、UTF-16BE 三种文件，由 PureDb 导入、原地读取并写回，再由 Python 核对索引结果、默认值和 `integrity_check`。Python 随附的 DLL 在独立 .NET 测试宿主中直接加载时发生异常，因此 3.49.1 的验证采用了两个进程交换文件的方式。

## 性能对照

| 原生存储操作 | 旧版（ms） | 本版（ms） | 旧版分配（B） | 本版分配（B） |
| --- | ---: | ---: | ---: | ---: |
| 另一张表更新后查范围，共 8 轮 | 1,319.345 | 0.223 | 189,163,484 | 81,264 |
| 完整校验 12,000 个事务帧 | 26.053 | 1.035 | 4,416,048 | 48 |
| 256 次读取 256 KiB BLOB | 79.895 | 25.864 | 135,445,096 | 67,161,840 |
| 50,000 条 KV 分批写入，Buffered | 10.929 | 11.094 | 22,768,648 | 22,780,268 |
| 50,000 条 KV 分批写入，Full | 1,338.402 | 1,345.341 | 22,778,440 | 22,783,296 |

跨表负载每轮对 `state` 更新一行，再从 10 万行的 `records` 取 20 条。BLOB 测试把页缓存限制为 4 KiB，共读 64 MiB。两种批写都分为 50 个事务，每个事务写入 1,000 条记录。`Full` 保持原有的提交刷盘语义。

同一已建索引工作库反复打开、查询、关闭，每个版本共 93 次。完整往返取各轮总时间的中位数。

| 反复打开同一工作库 | 旧版（µs） | 本版（µs） | 耗时变化 |
| --- | ---: | ---: | ---: |
| 打开已有库 | 186.5 | 175.8 | -5.7% |
| 首次范围查询 | 202.3 | 197.3 | -2.5% |
| 关闭 | 46.9 | 52.2 | +11.3% |
| 完整开关及查询 | 438.8 | 424.9 | -3.2% |

原生 SQL 的 10 万行综合负载覆盖导入、更新、删除和维护。范围查询每次取 20 行。

| 原生 SQL | 旧版（ms） | 本版（ms） | 耗时变化 |
| --- | ---: | ---: | ---: |
| 每批 1,000 条，共插入 10 万行 | 263.956 | 268.238 | +1.6% |
| 导入后查询主键范围 30 次 | 25.366 | 25.674 | +1.2% |
| 检查点 | 340.189 | 329.260 | -3.2% |
| 检查点后查主键范围 30 次 | 3.933 | 4.210 | +7.1% |
| 热主键范围查询 10,000 次 | 76.918 | 85.404 | +11.0% |
| 更新 10,000 行 | 28.788 | 29.537 | +2.6% |
| 删除 10,000 行 | 15.286 | 13.960 | -8.7% |
| 压缩 | 291.960 | 288.768 | -1.1% |
| 关闭 | 5.699 | 5.808 | +1.9% |
| 压缩后重开并查首个主键范围 | 0.979 | 1.238 | +26.4% |
| 主键点查 10,000 次 | 8.197 | 8.122 | -0.9% |

SQLite 文件后端以 2,000 行、每行含 256 字节 BLOB 的相同数据库为起点。批写耗时按事务内的行数折算。

| SQLite 文件操作 | 旧版（µs/次） | 本版（µs/次） | 旧版分配（B/次） | 本版分配（B/次） |
| --- | ---: | ---: | ---: | ---: |
| SQLite 文件主键点查 | 0.833 | 0.770 | 1,517 | 1,352 |
| 完整镜像提交，插入 1,000 行 | 324.518 | 353.294 | 14,265 | 13,534 |
| 增量提交，等长更新 1,000 行 | 148.044 | 148.179 | 6,323 | 5,081 |

耗时增加的场景包括热主键范围查询（+11.0%）和 SQLite 完整镜像批量插入（+8.9%）。原生库压缩后的第一次打开及主键范围查询从 0.979 ms 增至 1.238 ms。反复打开同一工作库的完整往返则从 438.8 µs 降至 424.9 µs，两种结果对应不同的使用场景。

## 复测方法

在 Windows x64、20 个逻辑处理器、.NET SDK 10.0.402、运行时 10.0.15 和 SQLite 3.54.1 下，以提交 `b83e1db` 为基线。前后版本使用同一基准程序、同一份数据和同一磁盘。打开的是新数据库实例，操作系统文件缓存保留。本次结果适用于这个环境，Linux 和 ARM64 需要独立复测。

原生实验按「旧、新、新、旧」启动四个独立进程。每个进程先预热一轮，再测五轮，每个版本共十个样本，两种文件布局交替执行。内嵌实验每种布局各取五轮。对同一现有数据库的重复开关，各版本取三个独立进程，每个进程预热一轮后计时 31 轮。SQLite 文件主键点查各取九个进程，两个批处理各取五个进程，10 万行综合 SQL 负载各取七个进程。表中计时均使用中位数，原始记录保留了各轮耗时和可获得的分配量、CPU 时间。[Windows 原始测量与版本校验](../benchmarks/results/native-storage/windows.json)

```powershell
dotnet build PureDb.slnx -c Release
python scripts/prepare-sqlite.py
$startup = 'benchmarks/PureDb.Startup/bin/Release/net10.0/PureDb.Startup.dll'
dotnet $startup create artifacts/storage-fixture 100000
dotnet $startup storage artifacts/storage-fixture artifacts/storage-samples.json 5
dotnet $startup checkpoint-layout artifacts/storage-fixture artifacts/checkpoint-samples.json 8
dotnet $startup PureDb artifacts/storage-fixture artifacts/existing-file-samples.json 31
```

`create` 需要新的样本目录。跨版本复测时，创建两份相同的 Release 基准目录，分别放入基线和待测的 `PureDb.dll`，涉及 SQLite 文件后端时也替换配套的 `PureDb.SqliteCompatibility.dll`。`storage` 会在报告所在卷上创建临时工作库，测量后自动清理。原生格式双向校验另见 [check-native-format.py](../scripts/check-native-format.py)。

SQLite 文件和综合 SQL 场景可分别用以下命令复测。

```powershell
$compat = 'benchmarks/PureDb.CompatibilityBenchmarks/bin/Release/net10.0/PureDb.CompatibilityBenchmarks.dll'
dotnet $compat create artifacts/sqlite-file-fixture
dotnet $compat Compatibility point artifacts/sqlite-file-fixture artifacts/sqlite-point.json 1
dotnet $compat Compatibility batch1000 artifacts/sqlite-file-fixture artifacts/sqlite-insert.json 1
dotnet $compat Incremental batch_fixed_update artifacts/sqlite-file-fixture artifacts/sqlite-update.json 1
$scale = 'benchmarks/PureDb.ScaleBenchmarks/bin/Release/net10.0/PureDb.ScaleBenchmarks.dll'
dotnet $scale PureDb 100000 artifacts/sql-scale.json artifacts/sql-scale-work
```
