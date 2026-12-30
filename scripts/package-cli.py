"""Test the standalone binary, then preserve Unix executable permissions in release archives."""
from pathlib import Path
import shutil
import subprocess
import sys

rid = sys.argv[1]
assert rid in ("win-x64", "linux-x64", "linux-arm64")
windows = rid == "win-x64"
root = Path("artifacts")
stage = root / ("cli-" + rid)
stage.mkdir(exist_ok=False)
suffix = ".exe" if windows else ""
executable = stage / ("puredb" + suffix)
shutil.copy2(root / "cli" / ("PureDb.Cli" + suffix), executable)
subprocess.run([sys.executable, "scripts/test-cli.py", executable,
                "tests/PureDb.SqlTests/bin/Release/net10.0/PureDb.SqlTests.dll"], check=True)
shutil.copy2("LICENSE", stage)
shutil.copy2("docs/CLI.md", stage / "README.md")
destination = root / "cli-dist"
destination.mkdir(exist_ok=True)
shutil.make_archive(str(destination / ("puredb-" + rid)), "zip" if windows else "gztar", stage)
