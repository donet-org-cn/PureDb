"""Exercise the actual single-file NativeAOT executable, including its offline boundary."""
import csv
import io
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

executable, fixture = (Path(arg).resolve() for arg in sys.argv[1:3])
with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    if executable.suffix == ".dll":
        cli = ["dotnet", str(executable)]
    else:
        cli = [str(shutil.copy2(executable, root / executable.name))]
    database = root / "fixture.dbx"

    def run(*args, code=0, stdin=None):
        p = subprocess.run([*cli, *args], text=True, encoding="utf-8", input=stdin,
                           cwd=root, capture_output=True, timeout=30)
        assert p.returncode == code, (p.returncode, code, p.stdout, p.stderr)
        assert (not p.stderr if code == 0 else p.stderr and not p.stdout), p
        assert "secret-test-value" not in p.stderr
        return p.stdout

    run("info", database, code=3)
    assert not database.exists()
    with subprocess.Popen(["dotnet", str(fixture), "cli-fixture", str(database)], cwd=root,
                          text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as seed:
        try:
            assert seed.stdout.readline().strip() == "READY"
            run("tables", database, code=3)
        finally:
            seed.communicate("\n", timeout=30)
        assert seed.returncode == 0

    # Use a bare data file with no sidecars, and verify no new files or mutations.
    bare = root / "offline"
    bare.mkdir()
    path = bare / "data.dbx"
    original = database.read_bytes()
    path.write_bytes(original)
    mtime = path.stat().st_mtime_ns
    assert json.loads(run("info", path, "--format", "json"))["rows"][0][0] == "PUREDB01"
    assert "users" in run("tables", path)
    assert json.loads(run("schema", path, "users", "--format", "json"))["rows"][0] == ["id", "INTEGER", True, 1]
    result = json.loads(run("query", path, "-", "--readonly", "--limit", "1", "--format", "json",
                            stdin="SELECT id,name,n,b FROM users ORDER BY id"))
    assert result["rows"] == [["1", "Ada,李", "9223372036854775807", "base64:yv4="]]
    assert json.loads(run("query", path, "SELECT name FROM users WHERE id=2", "--format", "json"))["rows"] == [[None]]
    rows = list(csv.reader(io.StringIO(run("query", path, "SELECT name FROM users ORDER BY id", "--format", "csv"))))
    assert rows == [["name"], ["Ada,李"], [r"\N"]]
    run("query", path, "SELECT 1", "--limit", "0", code=2)
    for sql in ["DELETE FROM users", "SELECT 1; DELETE FROM users",
                "WITH c AS (SELECT 1) UPDATE users SET name='secret-test-value'",
                "SELECT 'secret-test-value'; SELECT 2", "BEGIN; COMMIT"]:
        run("query", path, "-", stdin=sql, code=4)
    assert path.read_bytes() == original and path.stat().st_mtime_ns == mtime and list(bare.iterdir()) == [path]
    print("PASS CLI offline lock, single SELECT, limits, UTF-8, JSON, CSV, errors, unchanged source and no sidecars")
