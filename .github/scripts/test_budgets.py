"""Check test-speed budgets from VSTest TRX results (epic #783, problem P10).

Each tier runs as its own `dotnet test` with its own TRX file name, because TRX doesn't record
xUnit traits. Per-test limits catch a slow test sitting in the wrong tier; the Small tier's wall
limit is the guarantee that keeps the fast gate fast. Per-test limits are loose on purpose: with
test assemblies running in parallel, the first test in a class can take seconds of warm-up that
says nothing about the test itself.

GitHub's runners differ in speed: the same Small tests take 14 to 31 s of wall, and every test's
duration moves with it (CON-87). With --reference, the wall limit is read on a median runner: the
run's wall divided by its runner factor, the median ratio of its tests' durations to the
reference's. A real slowdown still shows: a slower start, or new tests, raise the wall but not the
factor. One that slows every test alike reads as a slower runner, so the factor is capped at
MAX_FACTOR, a little above the slowest runner seen: no run reads as more than that much faster
than its wall, and a broad slowdown still fails once it passes that.

A factor below 1 is read as 1, so a fast runner is held to its raw wall (CON-90). About 4 s of the
wall (starting dotnet test and the test hosts, finding the assemblies) doesn't shrink on a fast
runner, so dividing the whole wall by a low factor inflated it: #931's 14 s on a 0.45x runner read
as 31.2 s and failed. No run under the limit is pushed over it.

That floor only works while the reference is a median runner's (CON-250). Written once on 2026-10-25
and never re-timed, by 2026-11-04 it read main's typical runner at 0.80: the tests had got faster,
not the runners. Every runner up to 1.25x a typical one then read below 1 and got no relief, and
#1133's run 41957977547, on a runner about 1.3x a typical one, read 1.01 and failed at 30.8 s. A
reference written from main's runs reads main's runners as faster within a week (one from the oldest 12 of 28
runs read the newest 12 at 0.89), so the nightly reads main's latest runs against it with
--check-reference and fails once their median factor leaves MIN_DRIFT..MAX_DRIFT, with a refreshed
reference attached to commit.

A median runner was never a stable thing to measure against (CON-294). GitHub hands out two kinds of
runner, one about 1.4x slower than the other, so a median of main's runs lands in whichever kind happened
to be the majority that week (10 of main's latest 15 were the slow kind). The reference CON-286 wrote
landed on the slow kind: 27 of 58 runs from 2026-11-06 to 11-08 read 26 to 31 s against the 30 s limit
with no test slower, and #1171's failed at 30.9 s then passed at 20 s on a rerun. The reference is now
the fastest quarter of the runs it is written from, which is GitHub's faster kind while that kind is at
least a quarter of the runs, and the drift check reads the fastest quarter the same way. The 30 s is on
that faster runner. The slower kind reads 1.2 to 1.56 against it, so MAX_FACTOR still leaves it room.

Usage:
  test_budgets.py --tier Small --trx small-tests.trx --max-test-seconds 10 --wall-seconds 22 --max-wall-seconds 30 \
      --reference .github/test-timings/small-reference.json
  test_budgets.py --tier Large --trx large-tests.trx            # no time limits, but every project must report
  test_budgets.py --trx small-tests.trx --write-reference .github/test-timings/small-reference.json RUN_DIR...
      # each RUN_DIR a downloaded test-results-small artifact; 20 or more runs, so its fastest quarter is GitHub's faster runners
  test_budgets.py --trx small-tests.trx --check-reference .github/test-timings/small-reference.json RUN_DIR...
      # main's latest runs, newest first; fails when the reference no longer reads their fastest quarter at about 1.
      # Fewer than 10 usable runs pass with a warning, also in the job summary: the reference was not checked
"""
import argparse
import glob
import json
import math
import os
import pathlib
import re
import statistics
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def seconds(duration: str) -> float:
    h, m, s = duration.split(":")
    return int(h) * 3600 + int(m) * 60 + float(s)


def expected_projects(solution: str) -> list[str]:
    """Test projects in the solution: tests/ projects that reference Microsoft.NET.Test.Sdk."""
    text = pathlib.Path(solution).read_text(encoding="utf-8")
    projects = []
    for path in re.findall(r'Project Path="(tests/[^"]+\.csproj)"', text):
        csproj = pathlib.Path(path)
        if csproj.exists() and "Microsoft.NET.Test.Sdk" in csproj.read_text(encoding="utf-8"):
            projects.append(str(csproj.parent).replace("\\", "/"))
    return sorted(projects)


# A reference test must take this long on a median runner to be timed well enough to compare.
MIN_REFERENCE_SECONDS = 0.01

# Below this many reference tests in a run, the factor says too little: the reference is stale.
MIN_MATCHED = 100

# Below this share of the reference's tests in a run, the reference has drifted from the suite.
MIN_MATCHED_SHARE = 0.8

# The slowest of the runs the reference came from was 1.26x a median runner (CON-87). A factor above
# this is read as this: past it, slower tests are the code's, not the runner's.
# Re-timed on 2026-11-04 (CON-250), main's slowest of 28 runs read 1.37 and #1133's failed one 1.36.
MAX_FACTOR = 1.5

# A faster runner than the reference's is read as the reference's: the fixed part of its wall would
# otherwise be scaled up with the rest (CON-90).
MIN_FACTOR = 1.0

# A reference is a median runner's only if it comes from several runners.
MIN_REFERENCE_RUNS = 5

# The reference, and the drift check, read the fastest this share of the runs (CON-294): GitHub's faster
# kind of runner while that kind is at least this share of them. Writing one takes enough runs that the
# fastest quarter is still MIN_REFERENCE_RUNS of them.
FAST_SHARE = 1 / 4
MIN_WRITE_RUNS = 20

# Two groups of runs whose median factors are this far apart are GitHub's two kinds of runner; closer,
# they are one kind's spread. Main's runs on 2026-11-08 were 0.72 to 1.10 and 1.22 to 1.61, medians 1.46x
# apart, while one kind alone spans up to 1.5x from its fastest run to its slowest, so a rule anchored on
# the fastest run can't tell them apart.
KIND_GAP = 1.25

# main's latest runs must read a median factor inside this band against the reference (CON-250).
# GitHub hands out two kinds of runner, about 0.7x and 1.2x a median one, so the median of 15 runs moved
# from 1.00 to 1.17 against a fresh reference; the stale one read 0.80 to 0.89. Below the band, slow
# runners get no relief from the floor at MIN_FACTOR; above it, slower code reads as slower runners.
MIN_DRIFT = 0.9
MAX_DRIFT = 1.25

# Fewer runs than this can't tell a stale reference from a lucky draw of runners.
MIN_DRIFT_RUNS = 10

# More runs than this timing too few of the reference's tests means main's test list has moved away from
# it, which turns the PR check's relief off just as surely; one or two are a crashed or cancelled run.
MAX_DRIFT_LEFT_OUT = 2


def durations(paths: list[str]) -> dict[str, float]:
    """Each passed test's duration by its full name, theory cases apart, across these TRX files."""
    found: dict[str, float] = {}
    for path in paths:
        for r in ET.parse(path).getroot().iterfind(".//t:UnitTestResult", NS):
            if r.get("outcome") == "Passed" and r.get("duration") is not None:
                name = r.get("testName")
                found[name] = found.get(name, 0.0) + seconds(r.get("duration"))
    return found


def runner_factor(run: dict[str, float], reference: dict[str, float]) -> tuple[float, int]:
    """How much slower than the reference's median runner this run's runner was, and on how many tests."""
    ratios = [run[name] / reference[name] for name in reference if name in run and reference[name] > 0]
    return (statistics.median(ratios) if ratios else 0.0), len(ratios)


def fastest_share(values: list[float]) -> list[float]:
    """The lowest FAST_SHARE of these runner factors, at least one: the faster kind of runner's (CON-294)."""
    return sorted(values)[:max(1, int(len(values) * FAST_SHARE))]


def faster_kind_runs(factors: list[float]) -> int:
    """How many of these runs are GitHub's faster kind of runner (CON-294): the lower of the two groups the
    sorted factors split into most cleanly, when the groups' medians are KIND_GAP apart; every run when
    they aren't, as one kind's spread."""
    logs = sorted(math.log(f) for f in factors if f > 0)
    best, split = 0.0, len(logs)
    for i in range(1, len(logs)):
        low, high = logs[:i], logs[i:]
        separation = len(low) * len(high) * (statistics.mean(high) - statistics.mean(low)) ** 2
        if separation > best:
            best, split = separation, i
    if split == len(logs) or statistics.median(logs[split:]) - statistics.median(logs[:split]) < math.log(KIND_GAP):
        return len(factors)
    return split


def too_few_faster(factors: list[float]) -> str | None:
    """Why the fastest quarter of these runs isn't only the faster kind's, or None when it is."""
    faster, quarter = faster_kind_runs(factors), len(fastest_share(factors))
    if faster >= quarter:
        return None
    return (f"only {faster} of {len(factors)} runs are GitHub's faster kind of runner, fewer than the fastest quarter's "
            f"{quarter}, so that quarter would read the slower kind")


def median_reference(runs: list[dict[str, float]], names: set[str]) -> dict[str, float]:
    """Each named test's median duration over the runs, kept when that is 10 ms or more."""
    reference = {}
    for name in sorted(names):
        median = statistics.median(r[name] for r in runs)
        if median >= MIN_REFERENCE_SECONDS:
            reference[name] = round(median, 6)
    return reference


def write_reference(out: str, trx_name: str, run_dirs: list[str]) -> dict[str, float]:
    """Each test's median duration over the fastest quarter of the runs, for tests every run timed, kept
    when that is 10 ms or more. The runs are ranked by their factor against all of them's median."""
    if len(run_dirs) < MIN_WRITE_RUNS:
        raise ValueError(f"a reference needs at least {MIN_WRITE_RUNS} runs, so its fastest quarter is several "
                         f"of GitHub's faster runners; got {len(run_dirs)}")
    runs = []
    for d in run_dirs:
        timed = durations(glob.glob(f"{d}/**/{trx_name}", recursive=True))
        if not timed:
            raise ValueError(f"{d} has no {trx_name} with timed results")
        runs.append(timed)
    common = set.intersection(*(set(r) for r in runs))
    everyone = median_reference(runs, common)
    factors = [runner_factor(r, everyone)[0] for r in runs]
    if (why := too_few_faster(factors)) is not None:
        raise ValueError(f"{why}; write it from runs with more of the faster kind")
    cutoff = fastest_share(factors)[-1]
    fastest = [r for r, f in zip(runs, factors, strict=True) if f <= cutoff]
    reference = median_reference(fastest, common)
    if len(reference) < MIN_MATCHED:
        raise ValueError(f"only {len(reference)} tests every run timed took 10 ms or more, and reading a runner's "
                         f"speed needs {MIN_MATCHED}")
    pathlib.Path(out).write_text(json.dumps(reference, indent=2) + "\n", encoding="utf-8")
    return reference


def reference_drift(reference: dict[str, float], trx_name: str, run_dirs: list[str]) -> tuple[float, list[float]]:
    """The median runner factor of the fastest quarter of these runs against the reference, and each run's:
    about 1 while the reference is GitHub's faster runners' (CON-294). A run that timed too few of its
    tests says nothing and is left out."""
    factors = []
    for d in run_dirs:
        factor, matched = runner_factor(durations(glob.glob(f"{d}/**/{trx_name}", recursive=True)), reference)
        if matched >= max(MIN_MATCHED, MIN_MATCHED_SHARE * len(reference)):
            factors.append(factor)
    return (statistics.median(fastest_share(factors)) if factors else 0.0), factors


def results(trx_name: str, projects: list[str]):
    """Every test result in the tier, plus the projects that wrote no TRX for it.

    VSTest writes a TRX for every test project it runs, even one with no tests matching the
    tier's filter, so a missing file means that project never ran: a crash, a build problem or a
    filter typo, and its tests went unmeasured.
    """
    found, missing, skipped, untimed = [], [], [], []
    for project in projects:
        paths = sorted(glob.glob(f"{project}/TestResults/{trx_name}"))
        if not paths:
            missing.append(project)
        for path in paths:
            for r in ET.parse(path).getroot().iterfind(".//t:UnitTestResult", NS):
                name = re.sub(r"\(.*$", "", r.get("testName"))
                if r.get("outcome") == "NotExecuted":
                    skipped.append(name)  # [Fact(Skip = ...)]: never ran, so it has no duration by design
                elif r.get("duration") is None:
                    untimed.append(name)
                else:
                    found.append((name, seconds(r.get("duration"))))
    return found, missing, skipped, untimed


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--tier")
    p.add_argument("--trx", required=True, help="TRX file name each test project wrote, e.g. small-tests.trx")
    p.add_argument("--max-test-seconds", type=float)
    p.add_argument("--wall-seconds", type=float, default=-1, help="measured wall time of the tier's dotnet test step")
    p.add_argument("--max-wall-seconds", type=float)
    p.add_argument("--solution", default="Connapse.slnx", help="where the expected test projects are listed")
    p.add_argument("--reference", help="per-test durations on a fast runner; the wall limit is read on that runner")
    p.add_argument("--write-reference", help="write a reference from the run directories given, and check nothing")
    p.add_argument("--check-reference", help="read the run directories given against this reference, and check nothing else")
    p.add_argument("runs", nargs="*", help="with --write-reference or --check-reference: downloaded test-results artifacts, one per run")
    a = p.parse_args(argv)

    if a.check_reference:
        reference = json.loads(pathlib.Path(a.check_reference).read_text(encoding="utf-8"))
        median, factors = reference_drift(reference, a.trx, a.runs)
        print(f"{a.check_reference} reads {len(factors)} of {len(a.runs)} runs, the fastest quarter at a median runner factor of {median:.2f}: "
              + ", ".join(f"{f:.2f}" for f in factors))
        if len(a.runs) - len(factors) > MAX_DRIFT_LEFT_OUT:
            print(f"::error::{len(a.runs) - len(factors)} of {len(a.runs)} runs timed too few of the reference's tests: "
                  f"main's test list has moved away from it; refresh it with --write-reference from recent runs' artifacts")
            return 1
        if len(factors) < MIN_DRIFT_RUNS:
            # A quiet period on main, not a fault (CON-367): a failure here each night hides the real ones.
            message = (f"The speed reference {a.check_reference} was not checked. Number of usable runs: {len(factors)}. "
                       f"The check needs {MIN_DRIFT_RUNS} or more.")
            print(f"::warning::{message}")
            if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
                with open(summary, "a", encoding="utf-8") as f:
                    f.write(f"{message}\n")
            return 0
        if (why := too_few_faster(factors)) is not None:
            # A refresh from these runs would be the slower kind's, so the reference stays (CON-294).
            print(f"::warning::{why}: these runs can't tell whether {a.check_reference} has drifted, so it is kept")
            return 0
        if not MIN_DRIFT <= median <= MAX_DRIFT:
            short = (f"; these {len(a.runs)} runs are too few to write one from, so download {MIN_WRITE_RUNS} or more"
                     if len(a.runs) < MIN_WRITE_RUNS else "")
            print(f"::error::{a.check_reference} reads main's runs at {median:.2f}, outside {MIN_DRIFT:g} to {MAX_DRIFT:g}: "
                  f"it no longer describes GitHub's faster runners, so the Small wall's slow-runner relief is off; refresh it "
                  f"with --write-reference from {MIN_WRITE_RUNS} or more recent runs' artifacts{short}")
            return 1
        return 0

    if a.write_reference:
        try:
            reference = write_reference(a.write_reference, a.trx, a.runs)
        except ValueError as e:
            print(f"::error::{e}")
            return 1
        print(f"Wrote {len(reference)} tests from {len(a.runs)} runs to {a.write_reference}")
        return 0
    if not a.tier:
        p.error("--tier is required")

    projects = expected_projects(a.solution)
    found, missing, skipped, untimed = results(a.trx, projects)
    tests = sorted(found, key=lambda t: t[1], reverse=True)
    print(f"{a.tier}: {len(tests)} tests, {sum(t for _, t in tests):.1f} s summed, {len(skipped)} skipped")
    for name, t in tests[:20]:
        print(f"  {t:7.2f} s  {name}")

    failures = []
    for project in missing:
        failures.append(f"{project} wrote no {a.trx}; its {a.tier} tests did not run")
    for name in untimed:
        failures.append(f"{name} ran but its result has no duration, so its speed can't be checked")
    if not tests:
        failures.append(f"{a.tier} ran no tests at all; a tier that measures nothing proves nothing")
    if a.max_test_seconds is not None:
        over = [(n, t) for n, t in tests if t > a.max_test_seconds]
        for n, t in over:
            failures.append(f"{n} took {t:.2f} s, over the {a.tier} limit of {a.max_test_seconds:g} s; "
                            f"give its class a larger Size trait or make it faster")
    if a.max_wall_seconds is not None:
        if a.wall_seconds is None or a.wall_seconds < 0:
            failures.append(f"{a.tier} has a wall limit but no --wall-seconds was measured")
        else:
            wall, on = a.wall_seconds, "wall"
            if a.reference:
                reference = json.loads(pathlib.Path(a.reference).read_text(encoding="utf-8"))
                run = durations([path for project in projects for path in glob.glob(f"{project}/TestResults/{a.trx}")])
                factor, matched = runner_factor(run, reference)
                if matched < max(MIN_MATCHED, MIN_MATCHED_SHARE * len(reference)):
                    failures.append(f"only {matched} of the {len(reference)} tests in {a.reference} ran, too few to tell "
                                    f"the runner's speed; refresh it with --write-reference from recent runs' artifacts")
                    wall = None
                else:
                    capped = min(max(factor, MIN_FACTOR), MAX_FACTOR)
                    note = (f", capped at {MAX_FACTOR:g}" if capped < factor
                            else f", read as {MIN_FACTOR:g}" if capped > factor else "")
                    print(f"{a.tier} runner factor {factor:.2f}{note} over {matched} reference tests: "
                          f"{a.wall_seconds:g} s wall is {a.wall_seconds / capped:.1f} s on a fast runner")
                    wall, on = a.wall_seconds / capped, "on a fast runner"
            if wall is not None and wall > a.max_wall_seconds:
                failures.append(f"{a.tier} tier took {wall:.1f} s {on}, over its {a.max_wall_seconds:g} s budget")
            elif wall is not None:
                print(f"{a.tier} wall: {wall:.1f} s {on}, of {a.max_wall_seconds:g} s")

    for f in failures:
        print(f"::error::{f}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
