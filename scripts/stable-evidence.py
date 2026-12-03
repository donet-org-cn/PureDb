"""Collect measured 1.0.0 samples and reproduce the report from the checked-in evidence."""
import argparse
from collections import defaultdict
import hashlib
import io
import json
from pathlib import Path
import re
from statistics import median
import subprocess
import zipfile

root = Path(__file__).resolve().parents[1]
archive = root / "benchmarks/results/stable/1.0.0"
document = root / "docs/STABLE-PERFORMANCE.md"
platforms = {"windows": ("Windows x64", "X64"), "linux": ("Linux ARM64", "Arm64")}
stages = ("before", "after", "sqlite")
path_check = "PASS native .dbx defaults, literal legacy paths, shared aliases, backup and SQLite exchange"
baseline = "a74edf81ebeb471500101bb849008db5afd4be19"
names = {"kv_get":"KV 主键命中", "kv_miss":"KV 主键未命中", "kv_range_20":"KV 二级范围 20 行", "kv_range_1000":"KV 二级范围 1,000 行",
         "sql_point":"SQL 主键取完整行", "sql_projection":"SQL 主键投影", "sql_range20":"SQL 二级范围 20 行", "sql_range1000":"SQL 二级范围 1,000 行",
         "sql_count":"SQL COUNT(*)", "sql_sum_scan":"SQL SUM 扫描", "sql_group":"分组计数", "sql_join":"INNER JOIN", "sql_left_join":"LEFT JOIN",
         "json_index":"JSON 表达式索引", "json_scan":"JSON 扫描计数", "json_binary_conversion":"JSONB 转换", "parallel_get_8":"八线程 KV 读取",
         "reopen_and_first_range":"重开并首次二级范围查询", "cache_limited_2MiB":"2 MiB 缓存读取", "shared_read":"四进程读取", "shared_update":"四进程原子更新"}
for mode in ("Buffered", "Full"):
    for key, label in {"single":"逐条插入", "concurrent8":"八线程插入", "batch1000":"批量插入", "batch_unique":"带唯一索引批量插入",
                       "batch_update":"批量更新", "batch_delete":"批量删除", "update":"逐条更新", "delete":"逐条删除",
                       "mixed":"更新后读取五次", "compact":"压缩"}.items():
        names[mode + "_" + key] = mode + " " + label


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")


def source_hash(tagged=False):
    if tagged and subprocess.run(["git", "rev-parse", "--verify", "--quiet", "refs/tags/v1.0.0"], cwd=root,
                                 stdout=subprocess.DEVNULL).returncode == 0:
        tree = subprocess.check_output(["git", "archive", "--format=zip", "refs/tags/v1.0.0", "--", "src", "Directory.Build.props", "global.json"], cwd=root)
        with zipfile.ZipFile(io.BytesIO(tree)) as source:
            contents = {n: source.read(n) for n in source.namelist() if n.endswith((".cs", ".csproj")) or n in ("Directory.Build.props", "global.json")}
    else:
        files = [p for p in (root / "src").rglob("*") if p.suffix in (".cs", ".csproj") and not {"bin", "obj"}.intersection(p.parts)]
        contents = {p.relative_to(root).as_posix(): p.read_bytes() for p in files + [root / "Directory.Build.props", root / "global.json"]}
    digest = hashlib.sha256()
    for name, raw in sorted(contents.items()):
        content = raw.decode("utf-8-sig").replace("\r\n", "\n").encode("utf-8")
        digest.update(name.encode("utf-8") + b"\0" + hashlib.sha256(content).digest())
    return digest.hexdigest().upper()


def collect(work, platform):
    focus = work / "focus"
    full = work / "comprehensive"
    assert (full / "COMPLETE").is_file()
    env = read(full / "after/environment.json")
    evidence = {"Platform": platform, "SourceSHA256": source_hash(), "FocusedEnvironment": read(focus / "environment.json"),
                "Baseline": env["BeforeCommit"], "Harness": env["IdenticalHarnessSHA256"], "RoundOrder": env["RoundOrder"],
                "Encryption": read(work / "encryption.json"), "Stages": {}}
    if (root / ".git").exists():
        evidence["ProductCommit"] = subprocess.check_output(["git", "log", "-1", "--format=%H", "--", "src", "Directory.Build.props", "global.json"], cwd=root, text=True).strip()
    elif (root / "validation-inputs.json").is_file():
        evidence["ProductCommit"] = read(root / "validation-inputs.json")["ProductCommit"]
    file_pair = work / "file-pair"
    assert (file_pair / "COMPLETE").is_file()
    evidence["SQLiteFiles"] = {s: [read(f) for f in sorted((file_pair / s).glob("*.json"))] for s in ("before", "after")}
    evidence["SQLiteFiles"]["Environment"] = read(file_pair / "environment.json")
    final_checks = work / "correctness-final.log"
    log = (final_checks if final_checks.is_file() else work / "correctness.log").read_text(encoding="utf-8-sig")
    def output_path(pattern, transcript=log):
        match = re.search(pattern, transcript, re.MULTILINE)
        assert match, pattern
        return Path(match.group(1).strip())
    parity = output_path(r"^PASS \d+ SQLite interoperability cases: (.+)$")
    required = [path_check, "PASS native encrypted KV, SQL, ADO, shared writes, tamper detection, backup and recovery",
                "PASS verified primary ranges isolate rows, projected BLOBs and compacted generations",
                "PASS standard SQLite remains readable when native encryption is requested on a compatibility connection",
                "PASS 134 differential SQL/JSON/JOIN queries against SQLite 3.54.1", "PASS 160 SQLite 3.54.1 differential sort queries"]
    assert all(line in log for line in required)
    aot_log = (work / "aot/PureDb.AotTests.run.log").read_text(encoding="utf-8")
    assert "dynamic code=False" in aot_log
    soak_log = work / "soak.log"
    evidence["Validation"] = {"PassedChecks": required, "AotDynamicCode": False, "Aot": read(work / "aot/manifest.json"),
                              "Soak": read(output_path(r"^PASS SOAK (.+)$", soak_log.read_text(encoding="utf-8-sig") if soak_log.is_file() else log)), "Format": read(work / "native-format/result.json"),
                              "SQLiteCases": read(parity / "sql-parity.json"), "FileCases": read(parity / "file-parity.json")}
    if platform == "linux":
        evidence["Validation"]["PartialWrite"] = read(work / "io/result.json")
    if (work / "legacy-compat.json").is_file():
        evidence["Validation"]["LegacyCompatibility"] = read(work / "legacy-compat.json")
    # The actual DLL loaded by each measurement is identified inside its own record.
    for stage in stages:
        context = full / ("after" if stage == "sqlite" else stage)
        prefix = "SQLite" if stage == "sqlite" else "Optimized"
        data = {k: [read(f) for f in sorted((focus / stage).glob(k + "-*.json"))] for k in ("scale", "image")}
        for field in ("raw", "memory", "ado", "steady"):
            reports = sorted((context / field).glob("*.json"))
            selected = [f for f in reports if f.stem.startswith(prefix) or
                        (field == "ado" and stage != "sqlite" and f.stem.split("-")[0] in ("Ado", "Core"))]
            data[field] = [read(f) for f in selected]
        evidence["Stages"][stage] = data
    verify(evidence, platform)
    write(archive / (platform + ".json"), evidence)


def verify(data, platform, tagged=False):
    assert data["SourceSHA256"] == source_hash(tagged), "Measured product inputs differ from the release source"
    env = data["FocusedEnvironment"]
    assert data["Baseline"] == baseline and env["Baseline"] == baseline[:7]
    assert data["RoundOrder"] == [["before", "after", "SQLite"], ["after", "SQLite", "before"], ["SQLite", "before", "after"]]
    assert data["Platform"] == platform and env["Rounds"] == 7
    assert env["Libraries"]["before"] != env["Libraries"]["after"]
    engines = ("Optimized", "Optimized", "SQLite")
    for stage, engine in zip(stages, engines):
        reports = data["Stages"][stage]
        libs = env["Libraries"]["after" if stage == "sqlite" else stage]
        assert len(reports["scale"]) == len(reports["image"]) == env["Rounds"]
        for record in reports["scale"]:
            assert record["Architecture"] == platforms[platform][1] and record["Rows"] == 100000
            assert record["SQLite"] == "3.54.1" and record["CoreSHA256"] == libs["PureDb.dll"]
            assert record["Engine"] == ("SQLite" if stage == "sqlite" else "PureDb")
            assert stage == "before" or record["CoreVersion"] == "1.0.0"
            assert record["HostSHA256"] == env["Harness"]["PureDb.ScaleBenchmarks"]
            assert len(record["Samples"]) == 11 and record["PageCacheBudgetBytes"] == 67108864
            assert record["AutomaticCheckpointBytes"] == 0 and all(v > 0 for v in record["CompactReopen"].values())
        assert {r["Repeat"] for r in reports["image"]} == set(range(1, 8))
        for record in reports["image"]:
            assert record["CoreSHA256"] == libs["PureDb.dll"] and record["CompatibilitySHA256"] == libs["PureDb.SqliteCompatibility.dll"]
            assert record["SQLite"] == "3.54.1" and record["Scenario"] == "batch1000" and record["Operations"] == 1000
            assert record["Engine"] == ("SQLite" if stage == "sqlite" else "Compatibility")
        assert len(reports["raw"]) == len(reports["memory"]) == 9 and len(reports["steady"]) == 3
        assert len(reports["ado"]) == (3 if stage == "sqlite" else 6)
        for record in reports["raw"]:
            assert record["Engine"] == engine and record["SQLite"] == "3.54.1"
            assert record["QueryWarmupMilliseconds"] == 500 and record["QueryMeasurementMilliseconds"] == 750
        if stage != "sqlite":
            assert all(r["LibrarySHA256"] == libs["PureDb.dll"] for k in ("raw", "memory", "ado", "steady") for r in reports[k])
        samples = groups(reports["raw"])
        assert len(samples) == 41 and all(len(s) == 3 and {v["Repeat"] for v in s} == {1, 2, 3} for s in samples.values())
    crypto = data["Encryption"]
    assert crypto["CoreSHA256"] == env["Libraries"]["after"]["PureDb.dll"] and crypto["Rows"] == 8192
    assert crypto["Rounds"] == 5 and len(crypto["Samples"]) == 40
    files = data["SQLiteFiles"]
    assert len(files["before"]) == 18 and len(files["after"]) == 54 and len(set(files["Environment"]["Hosts"].values())) == 1
    for stage in ("before", "after"):
        assert files["Environment"]["Cores"][stage] == env["Libraries"][stage]["PureDb.dll"]
        assert files["Environment"]["Compatibility"][stage] == env["Libraries"][stage]["PureDb.SqliteCompatibility.dll"]
        for r in files[stage]:
            assert r["CoreSHA256"] == files["Environment"]["Cores"][stage] and r["CompatibilitySHA256"] == files["Environment"]["Compatibility"][stage]
            assert r["SQLite"] == "3.54.1" and r["Repeat"] in (1, 2, 3) and r["Milliseconds"] > 0
    checks = data["Validation"]
    assert path_check in checks["PassedChecks"]
    assert checks["Soak"]["Operations"] >= 100000 and checks["Soak"]["CoreSHA256"] == crypto["CoreSHA256"]
    assert checks["Format"]["AfterSHA256"] == crypto["CoreSHA256"] and len(checks["Format"]["Cases"]) == 2 and all(c["Passed"] for c in checks["Format"]["Cases"])
    assert checks["SQLiteCases"]["Total"] == checks["SQLiteCases"]["Passed"] == 175 and checks["FileCases"]["Total"] == checks["FileCases"]["Passed"] == 66
    assert all(c["Passed"] for report in (checks["SQLiteCases"], checks["FileCases"]) for c in report["Cases"])
    assert not checks["AotDynamicCode"] and checks["Aot"]["Version"] == "1.0.0" and checks["Aot"]["AotDifferentialQueries"] >= 298 and checks["Aot"]["AotWarnings"] == 0
    assert tuple(map(int, checks["Aot"]["RuntimeVersion"].split("."))) >= (10, 0, 14), "NativeAOT predates the fix for GHSA-p3jp-9v83-76w9"
    if "LegacyCompatibility" in checks:
        old = checks["LegacyCompatibility"]
        assert old["CoreSHA256"] == crypto["CoreSHA256"] and old["IntegrityCheck"] == "ok" and old["IncrementalUpdatedRows"] == 1000
    if platform == "linux":
        assert checks["PartialWrite"]["ReopenIntegrityAndNextCommit"] and checks["Aot"]["RID"] == "linux-arm64"
    else:
        assert checks["Aot"]["RID"] == "win-x64"


def groups(reports):
    values = defaultdict(list)
    for record in reports:
        for sample in record["Samples"]:
            values[sample["Scenario"]].append(sample)
    return values


def time_per(samples):
    return median(s["Milliseconds"] * 1000 / s["Operations"] for s in samples)


def cpu_per(samples):
    return median((s["CpuMilliseconds"] + s.get("WorkerCpuMilliseconds", 0)) * 1000 / s["Operations"] for s in samples)


def table(headers, rows):
    return "\n".join("| " + " | ".join(map(str, row)) + " |" for row in [headers, ["---"] * len(headers), *rows])


def number(x):
    return f"{x:,.3f}"


def change(new, old):
    return f"{(new / old - 1) * 100:+.1f}%"


def scale_metric(records, name):
    if name in ("OpenMs", "FirstQueryMs"):
        return median(r["CompactReopen"][name] for r in records)
    return median(next(s["Milliseconds"] for s in r["Samples"] if s["Name"] == name) for r in records)


def render(evidence):
    paragraphs = ["# PureDb 1.0.0 与 SQLite 3.54.1",
        "旧版为优化前的 `a74edf8`。同机轮换旧版、新版与原版 SQLite，每次启动独立进程。三项专项各测七轮，41 项全面对照各测三轮，表内均为中位数。时间越低越好。",
        "## 三项瓶颈与改动",
        "- **热主键范围。** 原实现逐行查找相同的数据页，并在有界哈希表清空后重复做 CRC。新版在一次范围读取中保留上一数据页，在不可变主索引上按行记录已校验状态，并顺序解码前缀投影。变更索引代次后重新校验。\n- **SQLite 完整镜像批量插入。** 原实现对全部主键排序，反复定位并重新编码旧行，逐页比较和写入镜像。新版顺序归并旧表页与有序变更，按连续区段比较和写回。正式回滚日志和主库均保留持久化屏障。\n- **压缩后重开。** 原实现重复打开句柄和读取索引头，首次取表结构也会预取整组主索引项。新版延迟打开追加所需的第二个句柄，合并索引头与小元数据读取，直接取目录项。打开和首次查询分别计时。",
        "上轮报告的热范围 +11.0%、完整镜像 +8.9% 是两次构建的耗时中位数差。逐轮复查发现，两版热范围 CPU 中位数同为 78.125 ms，完整镜像同为 93.75 ms，两项的耗时区间也有重叠。压缩后重开则从 0.979 升至 1.238 ms，短到低于 CPU 计时器分辨率。历史样本无法把原来的差额精确分摊给某一行代码。本次拆分调用路径、计量分配和重复测量的结论见下表。[上轮原始样本](../benchmarks/results/native-storage/windows.json)",
        "专项库有 10 万行，每次主键范围取 20 行。完整镜像用 2,000 行、256 字节 BLOB、二级索引的现有标准 SQLite 文件，在单事务中再插入 1,000 行。SQLite 使用 DELETE/FULL 和独占锁，兼容包使用完整镜像路径。写入器直接生成页单元，INTEGER PRIMARY KEY 别名按格式编码为 NULL，避免逐行复制。计时后用原版 SQLite 重开，核对主键总和、行数、BLOB 长度和 `integrity_check`。",
        "重开总时间包括调用、打开、首查与核对结果，各子步骤分别取中位数。操作系统文件缓存照常工作。全面对照分别测试 Full 和 Buffered，SQLite 参考组使用 WAL，分别配 FULL 和 NORMAL 同步。查询先预热 500 ms，再计量至少 750 ms。CPU 包含工作子进程时间，RSS 是进程驻留内存。"]
    for key, (title, _) in platforms.items():
        paragraphs.append("## " + title)
        if key not in evidence:
            cross = archive / "arm64-cross-build.json"
            if key == "linux" and cross.is_file():
                metadata = read(cross)
                assert metadata["RuntimeTarget"].endswith("/linux-arm64") and metadata["ElfMachine"] == 183 and not metadata["NativeExecution"]
                runtime = next(f["version"] for f in metadata["Frameworks"] if f["name"] == "Microsoft.NETCore.App")
                paragraphs.append(f"已在 Windows 上交叉发布包含 .NET {runtime} 的自包含功能测试程序，检查了 ELF64、AArch64 架构和运行时依赖。该平台的原机功能验证与性能数字仍待取得。[交叉编译记录](../benchmarks/results/stable/1.0.0/arm64-cross-build.json)")
            else:
                paragraphs.append("尚未取得这个平台上 1.0.0 的完整实测结果。")
            continue
        data = evidence[key]
        runs = data["Stages"]
        hw = runs["after"]["scale"][0]
        paragraphs.append(f'{hw["OS"]}，{hw["Architecture"]}，{hw["CpuCount"]} 个逻辑 CPU，{hw["Runtime"]}。实测内核 SHA-256 为 `{hw["CoreSHA256"]}`。原始数据保留每轮耗时、CPU、内存、I/O 和文件大小。[本平台原始样本](../benchmarks/results/stable/1.0.0/{key}.json)')
        focused = []
        for name, label in [("range20_hot","热主键范围 10,000 次"), ("image","完整镜像插入 1,000 行"), ("reopen_and_first_range","压缩后重开并取首批"), ("OpenMs","其中打开文件"), ("FirstQueryMs","其中首次查询")]:
            times = [median(r["Milliseconds"] for r in runs[s]["image"]) if name == "image" else scale_metric(runs[s]["scale"], name) for s in stages]
            focused.append([label, *map(number, times), change(times[1], times[0])])
        paragraphs.append(table(["专项（ms）","旧版","1.0.0","SQLite","1.0.0 耗时变化"], focused))
        image_bytes = [median(r["AllocatedBytes"] for r in runs[s]["image"]) for s in stages[:2]]
        paragraphs.append(f"完整镜像插入 1,000 行的托管分配从 {image_bytes[0]/1000000:.2f} MB 变为 {image_bytes[1]/1000000:.2f} MB。SQLite 的原生分配不会计入 .NET 托管堆统计。")
        groups_by_stage = [groups(runs[s]["raw"]) for s in stages]
        wins = ties = losses = 0
        rows = []
        for name in sorted(groups_by_stage[1]):
            old, current, sqlite = [g[name] for g in groups_by_stage]
            times = list(map(time_per, (old, current, sqlite)))
            ratio = max(times[1:]) / min(times[1:])
            if ratio < 1.05: ties += 1
            elif times[1] < times[2]: wins += 1
            else: losses += 1
            rows.append([names[name], *map(number, times), change(times[1], times[0]), number(cpu_per(current)), number(cpu_per(sqlite))])
        paragraphs.append(f"41 项按每操作耗时计算，PureDb 领先 {wins} 项，差距小于 5% 的有 {ties} 项，SQLite 领先 {losses} 项。5% 是展示阈值。短操作的 CPU 数值受操作系统时钟粒度影响。")
        paragraphs.append(table(["负载","旧版 µs/op","1.0.0 µs/op","SQLite µs/op","1.0.0 耗时变化","1.0.0 CPU µs/op","SQLite CPU µs/op"], rows))
        memory = [[name, *[number(median(r["WorkingSetBytes"]/1048576 for r in runs[s]["memory"] if r["Scenario"] == name)) for s in stages]] for name in ("point","range","json")]
        paragraphs.append(table(["单独打开一个库的 RSS（MiB）","旧版","1.0.0","SQLite"], memory))
        ado = [groups([r for r in runs[s]["ado"] if r["Engine"] == engine]) for s, engine in [("after","Core"),("after","Ado"),("sqlite","SQLiteNative")]]
        paragraphs.append(table(["ADO 负载（µs/op）","PureDb SQL","PureDb ADO.NET","SQLite C API"], [[n, *[number(time_per(g[n])) for g in ado]] for n in sorted(ado[0])]))
        files = data["SQLiteFiles"]
        file_rows = []
        for name in ("point", "range20", "count", "reopen", "single_update", "batch1000"):
            values = []
            for stage, engine in [("before","Compatibility"),("after","Compatibility"),("after","Incremental"),("after","SQLite")]:
                rs = [r for r in files[stage] if r["Scenario"] == name and r["Engine"] == engine]
                assert len(rs) == 3 and {r["Repeat"] for r in rs} == {1, 2, 3}
                values.append(number(median(r["MicrosecondsPerOperation"] for r in rs)))
            file_rows.append([{"point":"主键读取", "range20":"二级范围取 20 行", "count":"行数", "reopen":"重开并点查", "single_update":"单条更新", "batch1000":"批量插入 1,000 行（每行）"}[name], *values])
        paragraphs.append(table(["标准 SQLite 文件（µs/op，三轮）","旧版完整镜像","1.0.0 完整镜像","1.0.0 启用增量","SQLite C API"], file_rows))
        paragraphs.append(table(["压缩并重开后的大小（MiB）","旧版","1.0.0","SQLite"], [[label, *[number(median(r[field]/1048576 for r in runs[s]["scale"])) for s in stages]] for field,label in [("MainFileBytes","主文件"), ("TotalFileBytes","含索引及协调文件")]]))
        paragraphs.append("**加密开销。** 以 32 字节密钥、Buffered、小事务各 128 行写入 8,192 条 256 字节 KV 数据，明文与密文交替执行，预热轮排除。每次读回完整校验内容，备份单独重开。口令派生耗时不在此表。")
        crypto = data["Encryption"]["Samples"]
        paragraphs.append(table(["加密负载（ms）","明文","密文","明文主文件 MiB","密文主文件 MiB"], [[n, *[number(median(s[field]/unit for s in crypto if s["Encrypted"] == enc and s["Name"] == n)) for field,unit in [("Milliseconds",1),("MainFileBytes",1048576)] for enc in (False,True)]] for n in ["insert_8192_buffered","reopen_8192","read_8192","backup_8192"]]))
        paragraphs.append("两条写入路径的缓冲方式不同，备份还包含一次真实刷盘。表中耗时描述这套数据库 API 的整体成本。重开密文库需要认证日志并重建索引。")
        checks = data["Validation"]
        paragraphs.append(f'NativeAOT 使用 .NET SDK {checks["Aot"]["SDK"]} 与运行时 {checks["Aot"]["RuntimeVersion"]}，构建记录中的 IL 裁剪和 AOT 警告数为 {checks["Aot"]["AotWarnings"]}。')
        paragraphs.append(f'兼容性实测通过 {checks["SQLiteCases"]["Passed"]} 个固定 SQL 用例、{checks["FileCases"]["Passed"]} 个文件互操作用例、134 条 SQL/JSON/JOIN 差分和 160 条排序差分。原生普通文件与基线双向读写，每方向 20,000 条 KV、2,000 行 SQL。随机变更 {checks["Soak"]["Operations"]:,} 次，实际 NativeAOT 程序在动态代码关闭时通过 7 组功能和 {checks["Aot"]["AotDifferentialQueries"]} 条扩展差分。')
        if "LegacyCompatibility" in checks:
            old = checks["LegacyCompatibility"]
            paragraphs.append(f'另用 rc.1 的 SQLite 兼容程序集搭配 1.0.0 核心执行完整镜像插入和增量更新。SQLite {old["SQLiteVersion"]} 读回完整镜像，SQLite {old["IndependentReadbackSQLite"]} 独立核对更新后的 1,000 个 BLOB，两份文件均通过完整性检查。')
    paragraphs.extend(["## 原生单文件",
        "普通原生工作库保留可重建的索引文件。在此前的 10 万行实验中，只复制主文件后首个二级范围查询为 137.05 ms，保留索引为 4.61 ms。追加内嵌完整索引的原型在八次检查点后占用 78.28 MiB，外置方案为 35.07 MiB。两种模式都能用 `Backup` 交付一个文件。加密工作库为防止索引明文落盘，在内存中重建索引。[单文件实测](NATIVE-STORAGE-PERFORMANCE.md) · [数据库加密](ENCRYPTION.md)",
        "## 复现", "使用仓库固定 SDK 构建 Release 并运行 `python scripts/prepare-sqlite.py`。七轮专项入口为 `scripts/run-stable-targets.py`，全面对照为 `scripts/run-release-pair.py`（传入相同基线 DLL 和完整 commit）。`python scripts/stable-evidence.py verify` 复核产品源文件指纹、样本分母、产品 DLL 哈希和文中数值。"])
    return "\n\n".join(paragraphs) + "\n"


parser = argparse.ArgumentParser(description=__doc__)
command = parser.add_subparsers(dest="action", required=True)
collect_cmd = command.add_parser("collect")
collect_cmd.add_argument("platform", choices=platforms)
collect_cmd.add_argument("work", type=Path)
collect_cmd.add_argument("--platform-only", action="store_true", help="Validate and record only this host's fresh run")
command.add_parser("render", help="Regenerate the report from the validated platform records")
verify_cmd = command.add_parser("verify")
verify_cmd.add_argument("--release", action="store_true", help="Require evidence for both release architectures")
args = parser.parse_args()
if args.action == "collect":
    collect(args.work, args.platform)
    if args.platform_only:
        print("PASS measured source fingerprint, sample counts and build hashes:", args.platform)
        raise SystemExit(0)
evidence = {k: read(archive / (k + ".json")) for k in platforms if (archive / (k + ".json")).is_file()}
assert evidence
for name, item in evidence.items():
    verify(item, name, tagged=args.action == "verify" and not args.release)
report = render(evidence)
if args.action in ("collect", "render"):
    document.write_text(report, encoding="utf-8")
else:
    if args.release:
        assert evidence.keys() == platforms.keys(), "Missing measured Windows x64 or Linux ARM64 evidence for release"
    assert document.read_text(encoding="utf-8") == report, "Published report differs from measured medians"
print("PASS stable source fingerprint, sample counts, build hashes and medians:", ", ".join(evidence))
