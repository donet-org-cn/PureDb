"""Run interleaved primary-range, post-compaction reopen and SQLite image benchmarks."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess

root = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser()
parser.add_argument("before", type=Path, help="Directory containing both baseline product DLLs")
parser.add_argument("output", type=Path)
parser.add_argument("--rounds", type=int, default=7)
args = parser.parse_args()
out = args.output.resolve()
if args.rounds < 1:
    parser.error("At least one round is required.")
out.mkdir(parents=True, exist_ok=False)
projects = ("PureDb.ScaleBenchmarks", "PureDb.CompatibilityBenchmarks")
hosts = {}
def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()

def execute(stage, project, *arguments):
    subprocess.run(["dotnet", str(hosts[stage, project]), *map(str, arguments)], cwd=root, check=True)

for stage in ("before", "after"):
    for project in projects:
        directory = out / "hosts" / stage / project
        shutil.copytree(root / "benchmarks" / project / "bin/Release/net10.0", directory)
        if stage == "before":
            for name in ("PureDb.dll", "PureDb.SqliteCompatibility.dll"):
                if (directory / name).exists():
                    shutil.copyfile(args.before / name, directory / name)
        hosts[stage, project] = directory / (project + ".dll")
    (out / stage).mkdir()
(out / "sqlite").mkdir()
library = root / "artifacts/sqlite/3.54.1" / ("sqlite3.dll" if os.name == "nt" else "libsqlite3.so")
os.environ["SQLITE_LIBRARY"] = str(library)
fixture = out / "file-fixture"
execute("after", projects[1], "create", fixture)
order = ("before", "after", "sqlite")
for repeat in range(args.rounds):
    rotation = repeat % len(order)
    for stage in order[rotation:] + order[:rotation]:
        binary = "after" if stage == "sqlite" else stage
        print(f"Round {repeat + 1}, {stage}", flush=True)
        execute(binary, projects[0], "SQLite" if stage == "sqlite" else "PureDb", 100000,
                out / stage / f"scale-{repeat + 1}.json", out / "data")
        execute(binary, projects[1], "SQLite" if stage == "sqlite" else "Compatibility", "batch1000",
                fixture, out / stage / f"image-{repeat + 1}.json", repeat + 1)
        # The file benchmark creates a private DB per process. Remove only its generated work directory.
        generated = out / stage / "data"
        if generated.is_dir() and not generated.is_symlink() and generated.resolve().parent == out / stage:
            shutil.rmtree(generated)
manifest = {"Baseline": "a74edf8", "Machine": platform.machine(), "OS": platform.platform(), "Rounds": args.rounds,
            "SQLiteSHA256": digest(library), "Harness": {p:digest(hosts["after",p]) for p in projects},
            "Libraries": {s:{n:digest(hosts[s,projects[1]].parent/n) for n in ("PureDb.dll","PureDb.SqliteCompatibility.dll")}
                          for s in ("before","after")}}
assert all(digest(hosts["before",p]) == manifest["Harness"][p] for p in projects)
(out / "environment.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
