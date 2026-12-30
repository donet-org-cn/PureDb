# 1.2.0 主键分页 JOIN 测量

[Issue #1](https://github.com/donet-org-cn/PureDb/issues/1) 的工作负载包含十万条订单、一个用户和两个订单索引。每笔事务插入 500 条。游标为 `long.MaxValue`，每次新建一条 ADO.NET 命令、读取全部结果并核对 50 个降序 ID 和用户名。

```sql
SELECT o.id, o.created, u.name, o.product, o.category, o.amount
FROM orders o JOIN users u ON u.id = o.user_id
WHERE o.id < $p0 ORDER BY o.id DESC LIMIT 50;
```

## 结果

Windows x64，.NET 10.0.15，Release。PureDb 使用 Shared / Full，SQLite 3.54.1 使用 Microsoft.Data.Sqlite 10.0.12、WAL / FULL。每轮建新库，跳过每项首个查询，取随后 20 次的上中位数，再取三轮中位数。两版 PureDb 按旧新、新旧、旧新顺序测试。SQLite 在这六轮之后用相同建表、插入、查询和校验逻辑测三轮。表中单位为 ms/次，不含建库时间。

| 查询 | 1.1.0 | 1.2.0 | SQLite 3.54.1 |
| --- | ---: | ---: | ---: |
| 单表 3 列 | 0.0289 | 0.0269 | 0.0255 |
| 直接 JOIN | 60.7837 | 0.0377 | 0.0282 |
| 先取 50 行再连接的 CTE | 0.0434 | 0.0886 | 0.0587 |

直接 JOIN 单次调用线程的托管分配从 49,046,320 字节降到 16,992 字节。SQLite 对照为 2,720 字节，未计其原生分配，且两种提供程序的行物化方式不同。此结果只代表本机样例。多用户、冷读、加密和实际订单分布需要另测。

| 直接 JOIN | 第一轮 | 第二轮 | 第三轮 |
| --- | ---: | ---: | ---: |
| 1.1.0 | 63.9674 | 60.7837 | 60.3274 |
| 1.2.0 | 0.0389 | 0.0360 | 0.0377 |
| SQLite | 0.0281 | 0.0345 | 0.0282 |

短测中 CTE 变慢。此前它紧跟在高开销的通用 JOIN 后，两个版本进入 CTE 时的预热状态不同。独立进程重开同一份十万行数据库，只执行 CTE，预热 1,000 次后测 201 次。三轮中位数分别为旧版 0.0995、0.0916、0.0910 ms，新版 0.0943、0.0916、0.0909 ms，组间中位数均为 0.0916 ms。两者调用线程分配均为 84,560 字节。预热状态可能解释短测差异，未在独立预热测试中观察到持续退化。

## 执行计划与复现

1.1.0 对主键等值连接有专用计划，范围 JOIN 进入通用执行路径，左侧顺序信息丢失，连接后还要遍历候选行执行 TopSort。1.2.0 的 `PrimaryKeyRangeSeek -> PrimaryKeyIndexJoin -> Limit` 按左主键顺序读行，按右表主键定位，复用相邻的同键查找。只有连接和 WHERE 都通过才计入 OFFSET 和 LIMIT。出现缺失用户、LEFT JOIN 补空、右侧过滤时，先截断左表并不总是等价。

适用范围为原生持久主索引、两表 INNER 或 LEFT 等值连接、右键是整数主键、直接列投影、左主键有序分页。带未提交写入的事务、加密库、SQLite 兼容文件和其他不满足条件的查询保留通用路径。

```sh
dotnet run -c Release --project tests/PureDb.AdoNetTests -- --join-benchmark
```

[基准源代码](../tests/PureDb.AdoNetTests/JoinBenchmark.cs) 也可复制到旧版 `85ac5d7` 的同名测试工程并加上 [Program.cs](../tests/PureDb.AdoNetTests/Program.cs) 的参数分支。正确性用例覆盖游标变化、NULL、非整数边界、两种排序方向、缺失用户、外连接、右侧过滤、分页偏移、BLOB 所有权和事务内写入。
