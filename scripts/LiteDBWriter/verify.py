"""Rebuild the log writer twice and compare the complete decompiled trees."""

import argparse
import difflib
import os
from pathlib import Path
import subprocess
import tempfile


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
DLL = ROOT / "Assemblies" / "LiteDB.dll"
CHANGED = {
    "LiteDB/LiteDatabase.cs",
    "LiteDB.Engine/CollectionService.cs",
    "LiteDB.Engine/DiskService.cs",
    "LiteDB.Engine/DiskWriterQueue.cs",
    "LiteDB.Engine/LiteEngine.cs",
    "LiteDB.Engine/QueryExecutor.cs",
    "LiteDB.Engine/Snapshot.cs",
    "LiteDB.Engine/SysDump.cs",
    "LiteDB.Engine/TransactionService.cs",
    "LiteDB.Engine/TransactionMonitor.cs",
    "LiteDB.Engine/MemoryCache.cs",
    "LiteDB.Engine/WalIndexService.cs",
}
ADDED = {"LiteDB.Engine/ILogWait.cs", "LiteDB.Engine/LogWriter.cs"}


def sources(root):
    return {file.relative_to(root).as_posix(): file.read_bytes()
            for file in root.rglob("*") if file.is_file()}


def compare(old, new):
    before = sources(old)
    after = sources(new)
    changed = {name for name in before.keys() & after.keys() if before[name] != after[name]}
    added = after.keys() - before.keys()
    missing = before.keys() - after.keys()
    if changed != CHANGED or added != ADDED or missing:
        raise SystemExit(f"Unexpected tree changes. Changed {sorted(changed)}, added {sorted(added)}, removed {sorted(missing)}")
    for name in sorted(changed | added):
        original = before.get(name, b"").decode("utf-8-sig").splitlines()
        current = after[name].decode("utf-8-sig").splitlines()
        for line in difflib.unified_diff(original, current, "previous/" + name, "current/" + name, lineterm=""):
            print(line)
    print(f"{len(before) - len(changed)} files unchanged, {len(changed)} changed, {len(added)} added.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("previous", type=Path, help="The preceding Core binary with full-size buffers")
    parser.add_argument("--ilspy", default="ilspycmd", help="Path to ilspycmd or ilspycmd.dll")
    args = parser.parse_args()
    dotnet = os.environ.get("DOTNET", "dotnet")
    ilspy = [dotnet, args.ilspy] if args.ilspy.endswith(".dll") else [args.ilspy]
    with tempfile.TemporaryDirectory(prefix="litedb-writer-") as folder:
        scratch = Path(folder)
        try:
            subprocess.run([dotnet, "build", HERE / "LiteDBWriter.csproj", "-c", "Release",
                            "-m:1", "-p:UseSharedCompilation=false"], check=True, cwd=HERE)
        finally:
            subprocess.run([dotnet, "build-server", "shutdown"], check=True, cwd=HERE)
        tool = HERE / "bin" / "Release" / "net6.0" / "LiteDBWriter.dll"
        for n in (1, 2):
            output = scratch / f"candidate-{n}.dll"
            subprocess.run([dotnet, tool, args.previous, output], check=True)
            if output.read_bytes() != DLL.read_bytes():
                raise SystemExit(f"Build {n} differs from {DLL}")
        print("Both builds match the checked-in binary byte for byte.")
        for path, library in (("previous", args.previous), ("current", DLL)):
            (scratch / path).mkdir()
            subprocess.run([*ilspy, "-p", "-o", scratch / path, library], check=True)
        compare(scratch / "previous", scratch / "current")


if __name__ == "__main__":
    main()
