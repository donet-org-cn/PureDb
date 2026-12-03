"""Run release correctness, SQLite comparisons and AOT in sequence on a supported native host."""
import argparse
import os
from pathlib import Path
import platform
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
p = argparse.ArgumentParser(description=__doc__)
p.add_argument("baseline", type=Path, help="The two product DLLs from optimization baseline a74edf8")
p.add_argument("output", type=Path, help="New result directory")
p.add_argument("--fixture", type=Path, help="Use an existing verified 100,000-row fixture")
p.add_argument("--sdk", default="dotnet", help="Pinned SDK executable for native format and AOT builds")
p.add_argument("--platform-only", action="store_true", help="Collect this host's samples for a later combined report")
a = p.parse_args()
if platform.system() == "Linux" and platform.machine().lower() in ("arm64", "aarch64"):
    host, rid, library = "linux", "linux-arm64", "libsqlite3.so"
elif platform.system() == "Windows" and platform.machine().lower() in ("amd64", "x86_64"):
    host, rid, library = "windows", "win-x64", "sqlite3.dll"
else:
    p.error("Use a native Windows x64 or Linux ARM64 host.")
before, work = a.baseline.resolve(), a.output.resolve()
for name in ("PureDb.dll", "PureDb.SqliteCompatibility.dll"):
    if not (before / name).is_file():
        p.error("Missing baseline " + name)
work.mkdir(parents=True, exist_ok=False)
os.chdir(root)
sqlite = root / "artifacts/sqlite/3.54.1" / library
os.environ["SQLITE_LIBRARY"] = str(sqlite)
py = sys.executable
core = root / "src/PureDb/bin/Release/net10.0/PureDb.dll"


def run(name, *command):
    print(name, flush=True)
    log = work / (name + ".log")
    with log.open("w", encoding="utf-8") as out:
        result = subprocess.run(list(map(str, command)), stdout=out, stderr=subprocess.STDOUT)
    if result.returncode:
        tail = log.read_text(encoding="utf-8", errors="replace")[-6000:]
        print(tail, file=sys.stderr)
        if os.environ.get("GITHUB_ACTIONS") == "true":
            markers = ("Exception", "Error", "assert ", "failed", "No space left")
            lines = [line.strip() for line in tail.splitlines() if any(marker in line for marker in markers)]
            detail = "\n".join(lines[-6:])[:2000] or f"Exit code {result.returncode}"
            detail = detail.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
            print(f"::error file=scripts/run-stable-platform.py,title=Release test ({name})::{detail}", flush=True)
        raise SystemExit(result.returncode)


if not sqlite.is_file():
    run("sqlite", py, "scripts/prepare-sqlite.py")
fixture = a.fixture.resolve() if a.fixture else work / "fixture"
if not a.fixture:
    run("fixture", "dotnet", "benchmarks/PureDb.QueryBenchmarks/bin/Release/net10.0/PureDb.QueryBenchmarks.dll",
        "100000", "1", fixture, "--create", "--verify-only")
run("correctness", py, "scripts/test.py", fixture)
run("soak", "dotnet", "tests/PureDb.StorageTests/bin/Release/net10.0/PureDb.StorageTests.dll", "--soak", "1000000")
if host == "linux":
    run("partial-write", py, "scripts/test-io-limits.py", "--output", work / "io")
run("focus", py, "scripts/run-stable-targets.py", before, work / "focus", "--rounds", "7")
run("comprehensive", py, "scripts/run-release-pair.py", work / "comprehensive", fixture,
    "--before", before / "PureDb.dll", "--before-commit", "a74edf81ebeb471500101bb849008db5afd4be19", "--rounds", "3")
run("encryption", "dotnet", "benchmarks/PureDb.Startup/bin/Release/net10.0/PureDb.Startup.dll", "encryption", work / "encryption.json", "5")
run("sqlite-files", py, "scripts/run-file-pair.py", work / "file-pair", "--before", before)
run("native-format", py, "scripts/check-native-format.py", before / "PureDb.dll", core, work / "native-format", "--dotnet", a.sdk)
run("aot", py, "scripts/publish-deployment.py", work / "aot", "--rid", rid, "--sqlite", sqlite, "--dotnet", a.sdk, "--validate-only")
collect_options = ["--platform-only"] if a.platform_only else []
run("collect", py, "scripts/stable-evidence.py", "collect", host, work, *collect_options)
print("PASS", rid, "correctness, SQLite benchmarks, encrypted storage, native format and NativeAOT", flush=True)
