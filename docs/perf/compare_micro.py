"""Compare alternated runs of the micro bench.

Usage:
    python docs/perf/compare_micro.py --base base-1.jsonl base-2.jsonl ... --cand cand-1.jsonl cand-2.jsonl ...
    python docs/perf/compare_micro.py --self-test

Run n of the base is paired with run n of the candidate, so start them in turn. The script exits with
code 1 when a file cannot be read, when a run reports errors or holds no case, when two runs do not
hold the same cases, when an allocation count differs between two runs of the same exe, or when the
two sides have different numbers of runs. A bench older than commit b8d3bd7 writes no `errors` field.
The script then says so, and the exit code of that bench run is the only error check. It also says
when the two sides ran a case on different input.
"""

import argparse
import json
import statistics
import sys
from typing import NamedTuple


class Case(NamedTuple):
    allocs: float
    median_us: float
    work: tuple


class Run(NamedTuple):
    cases: dict
    errors_recorded: bool


def read_run(lines):
    cases, errors_recorded = {}, True
    for line in lines:
        if not line.strip():
            continue
        row = json.loads(line)
        errors = row.get("errors")
        if errors is None:
            errors_recorded = False
        elif errors != 0:
            raise ValueError(f"{row['case']}: the run reports {errors} errors")
        cases[row["case"]] = Case(row["allocsPerIter"], row["nsPerIter"]["median"] / 1000.0, (row.get("rows"), row.get("bytes")))
    if not cases:
        raise ValueError("a result file holds no case")
    return Run(cases, errors_recorded)


def exact_allocs(runs, case, side):
    counts = {run.cases[case].allocs for run in runs}
    if len(counts) != 1:
        raise ValueError(f"{case}: {side} allocation counts differ between runs: {sorted(counts)}")
    return counts.pop()


def compare(base_runs, cand_runs):
    if len(base_runs) != len(cand_runs) or not base_runs:
        raise ValueError(f"need the same number of runs on both sides, got {len(base_runs)} and {len(cand_runs)}")
    names = set(base_runs[0].cases)
    for run in base_runs + cand_runs:
        if set(run.cases) != names:
            odd = sorted(names ^ set(run.cases))
            raise ValueError(f"the runs do not hold the same cases, for example {odd[:3]}")
    rows = []
    for case in base_runs[0].cases:
        base_us = [run.cases[case].median_us for run in base_runs]
        cand_us = [run.cases[case].median_us for run in cand_runs]
        rows.append({
            "case": case,
            "base_allocs": exact_allocs(base_runs, case, "base"),
            "cand_allocs": exact_allocs(cand_runs, case, "candidate"),
            "base_us": statistics.median(base_us),
            "cand_us": statistics.median(cand_us),
            "base_range": (min(base_us), max(base_us)),
            "cand_range": (min(cand_us), max(cand_us)),
            "cand_faster": sum(c < b for b, c in zip(base_us, cand_us)),
            "pairs": len(base_us),
            "same_input": len({run.cases[case].work for run in base_runs + cand_runs}) == 1,
        })
    return rows


def sides_without_error_counts(base_runs, cand_runs):
    sides = (("base", base_runs), ("candidate", cand_runs))
    return [side for side, runs in sides if not all(run.errors_recorded for run in runs)]


def percent(before, after):
    return "n/a" if before == 0 else f"{(after - before) / before * 100:+.1f} %"


def render(rows):
    out = ["| Case | Allocs base | Allocs candidate | Change | Median µs base (range) | Median µs candidate (range) | Change | Candidate faster |",
           "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
    for r in rows:
        out.append(
            f"| `{r['case']}` | {r['base_allocs']:,.0f} | {r['cand_allocs']:,.0f} | {percent(r['base_allocs'], r['cand_allocs'])} "
            f"| {r['base_us']:,.1f} ({r['base_range'][0]:,.1f} to {r['base_range'][1]:,.1f}) "
            f"| {r['cand_us']:,.1f} ({r['cand_range'][0]:,.1f} to {r['cand_range'][1]:,.1f}) "
            f"| {percent(r['base_us'], r['cand_us'])} | {r['cand_faster']}/{r['pairs']} |")
    return "\n".join(out)


def self_test():
    def line(case, allocs, median_ns, errors=0):
        row = {"case": case, "allocsPerIter": allocs, "nsPerIter": {"median": median_ns}}
        if errors is not None:
            row["errors"] = errors
        return json.dumps(row)

    base = [read_run([line("a", 100, 2000 + i)]) for i in range(3)]
    cand = [read_run([line("a", 40, 1000 + i)]) for i in range(3)]
    (row,) = compare(base, cand)
    assert (row["base_allocs"], row["cand_allocs"], row["cand_faster"], row["pairs"]) == (100, 40, 3, 3), row
    assert percent(row["base_allocs"], row["cand_allocs"]) == "-60.0 %"
    assert abs(row["cand_us"] / row["base_us"] - 0.5) < 0.01, row
    assert sides_without_error_counts(base, cand) == []

    old_bench = [read_run([line("a", 100, 2000, errors=None)]) for _ in range(3)]
    assert sides_without_error_counts(old_bench, cand) == ["base"]
    assert [r["case"] for r in compare(old_bench, cand)] == ["a"]

    assert row["same_input"]
    other_input = [read_run([json.dumps({"case": "a", "errors": 0, "allocsPerIter": 40, "nsPerIter": {"median": 1000}, "rows": 9})]) for _ in range(3)]
    assert not compare(base, other_input)[0]["same_input"]
    assert not compare(base, [cand[0], cand[1], other_input[0]])[0]["same_input"]

    broken_inputs = (
        lambda: read_run([line("a", 1, 1, errors=2)]),
        lambda: read_run([]),
        lambda: compare(base, cand[:2]),
        lambda: compare(base, [cand[0], cand[1], read_run([line("a", 41, 1000)])]),
        lambda: compare(base, [cand[0], cand[1], read_run([line("a", 40, 1000), line("only_here", 1, 1)])]),
        lambda: compare([read_run([line("a", 100, 2000), line("only_base", 1, 1)])] * 3, cand),
    )
    rejected = 0
    for broken in broken_inputs:
        try:
            broken()
        except ValueError:
            rejected += 1
    assert rejected == len(broken_inputs), rejected
    print(f"self-test passed: 3 comparisons, {rejected} planted faults rejected")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base", nargs="+", default=[])
    parser.add_argument("--cand", nargs="+", default=[])
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    if args.self_test:
        self_test()
        return 0
    try:
        base_runs, cand_runs = ([read_run(open(path, encoding="utf-8")) for path in paths] for paths in (args.base, args.cand))
        rows = compare(base_runs, cand_runs)
        print(render(rows))
        for side in sides_without_error_counts(base_runs, cand_runs):
            print(f"\nThe {side} result files have no `errors` field. Check the exit code of those bench runs.")
        other_input = sum(not row["same_input"] for row in rows)
        if other_input:
            print(f"\nThe two sides ran {other_input} of {len(rows)} cases on different input (rows or bytes differ).")
    except (KeyError, TypeError, AttributeError) as error:
        print(f"error: not a result file of the micro bench ({type(error).__name__}: {error})", file=sys.stderr)
        return 1
    except (ValueError, OSError) as error:
        print(f"error: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
