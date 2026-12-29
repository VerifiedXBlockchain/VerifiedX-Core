"""
Run VerifiedXCore.Tests in several processes at once.

The suite runs one test at a time inside a process (tests share static state), so it uses one core. Separate
processes do not share that state, so the test classes are split into N groups of about equal time and each
group runs in its own `dotnet test` process against one shared build.

Usage: python scripts/test-sharded.py [out-dir] [shards] [timings-log] [--changed [BASE]] [--classes A,B,...]
  out-dir      a folder for the logs (default: TestResults/sharded under the repository)
  shards       how many processes (default: 6; 8 measured slower on a 20-core box, the disk is shared)
  timings-log  a previous run's log at normal verbosity, to balance the groups (optional)
  --changed    run only the test classes a change can affect: the classes in test files changed since BASE
               (default origin/devnet, plus uncommitted changes), the classes whose files name a top-level type
               declared in a changed source file, and every test that scans the source tree (the ratchets, which are
               cheap). The full suite is for the last run before a merge.
  --classes    run only these test classes (comma separated)

The build always goes to TestResults/sharded/build under the repository, whatever out-dir is: tests that read the
source tree find it by walking up from the build, and a build outside the repository made them fail.

The groups are balanced from TestResults/sharded/timings.json, which every run updates with the time each class
took, so a new out-dir balances as well as the last one did.

A failed class, and every class a shard did not report (its test host crashed, or it was cut short), is run again,
split over the same number of processes. A class not reported in that run either is run once more; only then is it
reported as unfinished. Only what fails again is reported as failed. The exit code is 1 when any test failed or did
not finish.

The tests write their temporary databases to one folder of their own, not the system temp folder: VFX_TEST_TEMP
when set, otherwise %LOCALAPPDATA%/VfxTestTemp (~/.cache/VfxTestTemp elsewhere). An antivirus exclusion for that
folder alone speeds the suite up without excluding the whole temp folder.
"""
import collections, glob, json, os, re, shutil, subprocess, sys, time

DOTNET = os.environ.get("DOTNET") or shutil.which("dotnet") or r"C:\Program Files\dotnet\dotnet.exe"
CLASS_OF = re.compile(r"VerifiedXCore\.Tests\.([A-Za-z0-9_]+)\.")
# VSTest also prints compound durations such as "[4 m 47 s]".
TIMED = re.compile(r"\s+(?:Passed|Failed|Skipped) VerifiedXCore\.Tests\.([A-Za-z0-9_]+)\..*\[<?\s*((?:\d+ *[hms] +){0,3}\d+(?:\.\d+)? *(?:ms|[smh]))\]")
REPORTED = re.compile(r"^\s+(?:Passed|Failed|Skipped) VerifiedXCore\.Tests\.([A-Za-z0-9_]+)\.", re.M)


def test_env():
    """The environment for the build and the test processes: their temp folder is one of their own (see above)."""
    base = os.environ.get("LOCALAPPDATA") or os.path.join(os.path.expanduser("~"), ".cache")
    tmp = os.path.abspath(os.environ.get("VFX_TEST_TEMP") or os.path.join(base, "VfxTestTemp"))
    os.makedirs(tmp, exist_ok=True)
    env = dict(os.environ)
    env["TMP"] = env["TEMP"] = env["TMPDIR"] = tmp
    return env, tmp


def parse_args(argv):
    positional, changed, classes = [], None, None
    i = 0
    while i < len(argv):
        a = argv[i]
        if a == "--changed":
            changed = "origin/devnet"
            if i + 1 < len(argv) and not argv[i + 1].startswith("--"):
                changed = argv[i + 1]; i += 1
        elif a == "--classes":
            classes = [c.strip() for c in argv[i + 1].split(",") if c.strip()]; i += 1
        elif a in ("-h", "--help"):
            print(__doc__); sys.exit(0)
        else:
            positional.append(a)
        i += 1
    return positional, changed, classes


def main():
    repo = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    positional, changed, only = parse_args(sys.argv[1:])
    home = os.path.join(repo, "TestResults", "sharded")
    out = os.path.abspath(positional[0]) if len(positional) > 0 else home
    shards = int(positional[1]) if len(positional) > 1 else 6
    timing_logs = [positional[2]] if len(positional) > 2 else sorted(glob.glob(os.path.join(out, "shard-*.log")))
    os.makedirs(out, exist_ok=True)
    os.makedirs(home, exist_ok=True)
    env, tmp = test_env()
    print(f"temp folder {tmp}")
    build = os.path.join(home, "build") + os.sep
    proj = os.path.join(repo, "VerifiedXCore.Tests", "VerifiedXCore.Tests.csproj")
    dll = os.path.join(build, "VerifiedXCore.Tests.dll")

    t0 = time.time()
    r = subprocess.run([DOTNET, "build", proj, f"-p:OutDir={build}", "--nologo", "-v", "q"], capture_output=True, text=True, env=env)
    if r.returncode != 0:
        print(r.stdout[-4000:], r.stderr[-2000:]); sys.exit("build failed")
    print(f"build {time.time() - t0:.0f} s")

    r = subprocess.run([DOTNET, "test", dll, "--list-tests"], capture_output=True, text=True, env=env)
    names = [l.strip() for l in r.stdout.splitlines() if l.startswith("    VerifiedXCore.Tests.")]
    if r.returncode != 0 or not names:
        print(r.stdout[-4000:], r.stderr[-2000:]); sys.exit("test discovery failed")
    by_class = collections.Counter()
    for n in names:
        cls = CLASS_OF.match(n)
        if cls: by_class[cls.group(1)] += 1
    print(f"{len(names)} tests in {len(by_class)} classes")

    selected = set(by_class)
    if only:
        selected = {c for c in only if c in by_class}
        missing = [c for c in only if c not in by_class]
        if missing:
            # A misspelled name must not pass for a run of it.
            print("no such test class:", ", ".join(missing)); sys.exit(1)
    elif changed:
        selected = changed_classes(repo, changed, set(by_class))
    if not selected:
        print("no test class to run"); sys.exit(0)
    if selected != set(by_class):
        print(f"running {sum(by_class[c] for c in selected)} tests in {len(selected)} classes")

    weight = class_weights(home, timing_logs, by_class)
    t1 = time.time()
    results = run_round(dll, env, out, "shard", sorted(selected), shards, weight, by_class)
    print(f"tests {time.time() - t1:.0f} s, total {time.time() - t0:.0f} s")
    save_timings(home, [res["log"] for res in results])

    passed = sum(res["passed"] for res in results)
    failed = sum(res["failed"] for res in results)
    skipped = sum(res["skipped"] for res in results)
    failures = sorted({f for res in results for f in res["failures"]})
    unreported = sorted({c for res in results for c in res["unreported"]})
    print(f"passed {passed}, failed {failed}, skipped {skipped}")
    for res in results:
        if res["unreported"]:
            print(f"  {os.path.basename(res['log'])} did not finish: {len(res['unreported'])} classes not reported")
    if not failures and not unreported:
        sys.exit(0)

    # Processes running at once can race (two take the same free port, or a timing test runs slow), and a test host
    # can crash. The classes with a failure, and every class a shard did not report, run again, split over the same
    # number of processes; a class still not reported runs once more. Only what fails again is reported as failed.
    again_classes = sorted({CLASS_OF.match(f).group(1) for f in failures} | set(unreported))
    t2 = time.time()
    again = run_round(dll, env, out, "rerun", again_classes, shards, weight, by_class)
    still = {f for res in again for f in res["failures"]}
    still_unreported = sorted({c for res in again for c in res["unreported"]})
    if still_unreported:
        # A class run once more is judged by that run alone: a failure of its cut-short run before is replaced.
        last = run_round(dll, env, out, "rerun2", still_unreported, shards, weight, by_class)
        retried = set(still_unreported)
        still = {f for f in still if CLASS_OF.match(f).group(1) not in retried} | {f for res in last for f in res["failures"]}
        still_unreported = sorted({c for res in last for c in res["unreported"]})
    print(f"run again: {len(again_classes)} classes, {time.time() - t2:.0f} s")
    still = sorted(still)
    for f in failures:
        print("  FAILED" if f in still else "  passed when run again (order or timing):", f)
    for f in still:
        if f not in failures: print("  FAILED", f)
    for c in still_unreported:
        print("  UNFINISHED (its test host stopped three times):", c)
    print(f"failed again: {len(still)}, unfinished: {len(still_unreported)}")
    sys.exit(1 if still or still_unreported else 0)


def run_round(dll, env, out, tag, classes, shards, weight, by_class):
    """Runs the classes in up to `shards` processes balanced by weight; one result per process."""
    groups = [[] for _ in range(max(1, min(shards, len(classes))))]
    load = [0.0] * len(groups)
    for c in sorted(classes, key=lambda c: weight.get(c, 0.25 * by_class[c]), reverse=True):
        i = load.index(min(load))
        groups[i].append(c); load[i] += weight.get(c, 0.25 * by_class[c])
    if tag == "shard":
        print("expected seconds per group:", [round(x) for x in load])
    procs = []
    for i, g in enumerate(groups):
        flt = "|".join(f"FullyQualifiedName~VerifiedXCore.Tests.{c}." for c in g)
        path = os.path.join(out, f"{tag}-{i}.log")
        log = open(path, "w", encoding="utf-8")
        procs.append((subprocess.Popen([DOTNET, "test", dll, "--filter", flt, "--logger", "console;verbosity=normal"],
                                       stdout=log, stderr=subprocess.STDOUT, cwd=out, env=env), log, path, g))
    results = []
    for p, log, path, g in procs:
        code = p.wait(); log.close()
        res = read_log(path)
        res["log"] = path
        reported = collections.Counter(REPORTED.findall(open(path, encoding="utf-8", errors="replace").read()))
        finished = res["totals"] and res["total"] >= sum(by_class[c] for c in g) and (code == 0 or res["failures"])
        # A class counts as reported only when every one of its tests was: a host that stopped mid-class leaves it out.
        res["unreported"] = [] if finished else [c for c in g if reported[c] < by_class[c]]
        if not finished and not res["unreported"]:
            # Every test's result was printed but the host did not end well (a nonzero exit with no failure, or no final
            # totals): something after the last test, a teardown or a finalizer, stopped it. Its classes run again rather
            # than the shard passing as if it had finished.
            res["unreported"] = list(g)
            res["crashed"] = True
        results.append(res)
    return results


def class_weights(home, timing_logs, by_class):
    """
    Seconds per class: the saved timings (wall time, set-up and tear-down included), then for a class they lack its time
    in the timing logs (read the same way), else a quarter second a test. The logs only fill gaps: the last run's logs are
    already in the saved timings, and read alone they leave the set-up out.
    """
    weight = {}
    saved = os.path.join(home, "timings.json")
    if os.path.exists(saved):
        try: weight.update(json.load(open(saved, encoding="utf-8")))
        except (ValueError, OSError): pass
    for log in [t for t in timing_logs if os.path.exists(t)]:
        for c, v in wall_measure(log).items():
            weight.setdefault(c, v)
    return {c: max(weight.get(c, 0.25 * k), 0.05 * k) for c, k in by_class.items()}


def seconds(duration):
    scale = {"h": 3600, "m": 60, "s": 1, "ms": 0.001}
    return sum(float(value) * scale[unit] for value, unit in re.findall(r"(\d+(?:\.\d+)?) *(ms|[hms])", duration))


def measure(logs):
    """Seconds per class in these logs: summed within a log, and a class in several logs counted once (its longest)."""
    measured = {}
    for timing in [t for t in logs if os.path.exists(t)]:
        one = collections.Counter()
        for line in open(timing, encoding="utf-8", errors="replace"):
            m = TIMED.match(line)
            if m:
                one[m.group(1)] += seconds(m.group(2))
        for c, v in one.items(): measured[c] = max(measured.get(c, 0.0), v)
    return measured


def wall_measure(log):
    """
    Seconds per class in one finished shard log, the shard's own setup and teardown included: what a test's own time
    leaves out of the shard's total time (each test's class set up and torn down, every database opened and closed) is
    shared among its classes by their number of tests. Balanced on test times alone, a shard of classes with heavy
    set-ups ran three times longer than expected and held the whole run.
    """
    text = open(log, encoding="utf-8", errors="replace").read() if os.path.exists(log) else ""
    own, count = collections.Counter(), collections.Counter()
    for line in text.splitlines():
        m = TIMED.match(line)
        if m:
            own[m.group(1)] += seconds(m.group(2))
            count[m.group(1)] += 1
    t = re.search(r"Total time:\s+([\d.]+)\s+(Minutes|Seconds)", text)
    if not t or not count: return dict(own)
    wall = float(t.group(1)) * (60 if t.group(2) == "Minutes" else 1)
    rest = max(0.0, wall - sum(own.values()))
    tests = sum(count.values())
    return {c: own[c] + rest * count[c] / tests for c in count}


def save_timings(home, logs):
    """Keeps each class's measured time, setup and teardown included, for the next run's balance."""
    path = os.path.join(home, "timings.json")
    saved = {}
    if os.path.exists(path):
        try: saved = json.load(open(path, encoding="utf-8"))
        except (ValueError, OSError): saved = {}
    for log in logs:
        saved.update({c: round(v, 2) for c, v in wall_measure(log).items()})
    with open(path, "w", encoding="utf-8") as f:
        json.dump(saved, f, indent=0, sort_keys=True)


def changed_classes(repo, base, known):
    """The test classes a change since `base` (and any uncommitted change) can affect; see --changed above."""
    def git(*args):
        r = subprocess.run(["git", *args], cwd=repo, capture_output=True, text=True)
        if r.returncode != 0:
            # A base git cannot compare (mistyped, or not fetched) must not pass for a branch with no change.
            print(f"git {' '.join(args)} failed:", r.stderr.strip()); sys.exit(1)
        return r.stdout.splitlines()
    files = set(git("diff", "--name-only", f"{base}...HEAD")) | set(git("diff", "--name-only", "HEAD")) \
        | set(git("ls-files", "--others", "--exclude-standard"))
    files = {f for f in files if f.endswith(".cs") and os.path.exists(os.path.join(repo, f))}
    tests_dir = os.path.join(repo, "VerifiedXCore.Tests")
    test_files = [p for p in glob.glob(os.path.join(tests_dir, "**", "*.cs"), recursive=True)
                  if os.sep + "bin" + os.sep not in p and os.sep + "obj" + os.sep not in p]
    declared = re.compile(r"\b(?:class|struct|record|interface|enum)\s+([A-Za-z_][A-Za-z0-9_]*)")
    # A type a test can name on its own: declared at the top of its namespace (indented at most one level), not nested.
    top_level = re.compile(r"^(?:    )?(?:(?:public|internal|static|sealed|abstract|partial|readonly|unsafe|ref)\s+)*"
                           r"(?:class|struct|record|interface|enum)\s+([A-Za-z_][A-Za-z0-9_]*)", re.M)
    text_of = {p: open(p, encoding="utf-8", errors="replace").read() for p in test_files}
    classes_in = {p: {c for c in declared.findall(t) if c in known} for p, t in text_of.items()}

    # A type a test class derives from: its name after the colon of another type's declaration.
    def derived_from(name):
        return re.compile(r"\b(?:class|struct|record)\s+[A-Za-z_][A-Za-z0-9_<>, ]*:\s*(?:[A-Za-z0-9_.<>]+\s*,\s*)*"
                          + re.escape(name) + r"\b")

    selected, types = set(), set()
    for f in files:
        path = os.path.join(repo, f)
        if f.startswith("VerifiedXCore.Tests/"):
            own = set(top_level.findall(text_of.get(path, "")))
            # Shared test code (a helper or fixture that is not itself a test class, or a base class other test classes
            # derive from) can change what any test does: then every class runs.
            shared = sorted(t for t in own if t not in known
                            or any(q != path and derived_from(t).search(u) for q, u in text_of.items()))
            if shared:
                print(f"changed shared test code in {f} ({', '.join(shared)}): running every class")
                return set(known)
            selected |= classes_in.get(path, set())
        elif f.startswith("VerifiedXCore/"):
            types |= set(top_level.findall(open(path, encoding="utf-8", errors="replace").read()))
    if types:
        names = re.compile(r"\b(?:" + "|".join(sorted(map(re.escape, types))) + r")\b")
        for p, t in text_of.items():
            if names.search(t): selected |= classes_in[p]
    # Tests that scan the source tree (ratchets) can be broken by any change, and are cheap.
    reads_source = re.compile(r"Directory\.(?:GetFiles|EnumerateFiles)\(")
    for p, t in text_of.items():
        if reads_source.search(t): selected |= classes_in[p]
    print(f"changed since {base}: {len(files)} .cs files, {len(types)} source types")
    return selected


def read_log(path):
    """Totals and failed tests from a `dotnet test` log at normal verbosity."""
    text = open(path, encoding="utf-8", errors="replace").read() if os.path.exists(path) else ""
    result = {"passed": 0, "failed": 0, "skipped": 0, "total": 0, "totals": False,
              "failures": sorted(set(re.findall(r"^\s+Failed (VerifiedXCore\.Tests\.\S+)", text, re.M)))}
    m = re.search(r"Failed:\s+(\d+), Passed:\s+(\d+), Skipped:\s+(\d+), Total:\s+(\d+)", text)
    if m:
        result.update(failed=int(m.group(1)), passed=int(m.group(2)), skipped=int(m.group(3)), total=int(m.group(4)), totals=True)
        return result
    t = re.search(r"\n\s*Total tests:\s+(\d+)", text)
    if t:
        result.update(total=int(t.group(1)), totals=True)
        for k in ("Passed", "Failed", "Skipped"):
            mm = re.search(rf"\n\s+{k}:\s+(\d+)", text)
            if mm: result[k.lower()] = int(mm.group(1))
    return result


if __name__ == "__main__":
    main()
