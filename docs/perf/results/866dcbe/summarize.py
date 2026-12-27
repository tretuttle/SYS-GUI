"""Print Markdown tables from PerfBenchmarkTests result files.

python summarize.py DIR            one table for the runs in DIR
python summarize.py BASE CHANGED   medians side by side
"""

import json
import statistics
import sys
from pathlib import Path


def load(directory):
    runs = [json.loads(p.read_text(encoding="utf-8")) for p in sorted(Path(directory).glob("csharp-*.json"))]
    if not runs:
        sys.exit(f"no csharp-*.json files in {directory}")
    if len({run["configuration"] for run in runs}) > 1:
        sys.exit(f"{directory} mixes Debug and Release runs")
    merged = {}
    for run in runs:
        for m in run["measurements"]:
            merged.setdefault((m["workload"], m["rows"]), []).append(m)
    return merged


def summary(measurements):
    medians = [m["medianUs"] for m in measurements]
    samples = sorted(us for m in measurements for us in m["samplesUs"])
    return {
        "n": f"{len(measurements)}x{measurements[0]['n']}",
        "min": samples[0],
        "median": statistics.median(medians),
        "p95": samples[-(-len(samples) * 95 // 100) - 1],
        "low": min(medians),
        "high": max(medians),
        "bytes": statistics.median(m["bytesPerOp"] for m in measurements),
        "work": {k: statistics.mean(m["work"][k] for m in measurements) for k in measurements[0]["work"]},
        "errors": sum(m["errors"] for m in measurements),
    }


def main(directories):
    tables = [{key: summary(ms) for key, ms in load(d).items()} for d in directories]
    if len(tables) == 1:
        print("| Workload | Rows | n | Min µs | Median µs | p95 µs | Range of run medians µs | Bytes per op | Work per op | Errors |")
        print("| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | --- | ---: |")
        for (workload, rows), s in sorted(tables[0].items()):
            work = ", ".join(f"{k} {v:.4g}" for k, v in s["work"].items() if v)
            print(f"| {workload} | {rows} | {s['n']} | {s['min']:.1f} | {s['median']:.1f} | {s['p95']:.1f} "
                  f"| {s['low']:.1f} to {s['high']:.1f} | {s['bytes']:,.0f} | {work} | {s['errors']} |")
        return
    base, changed = tables
    print("| Workload | Rows | Median µs | Run medians µs, base | Run medians µs, changed | Bytes per op |")
    print("| --- | ---: | --- | --- | --- | --- |")
    for key in sorted(base.keys() & changed.keys()):
        b, c = base[key], changed[key]
        print(f"| {key[0]} | {key[1]} | {b['median']:.1f} to {c['median']:.1f} | {b['low']:.1f} to {b['high']:.1f} "
              f"| {c['low']:.1f} to {c['high']:.1f} | {b['bytes']:,.0f} to {c['bytes']:,.0f} |")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    if len(sys.argv) not in (2, 3):
        sys.exit(__doc__)
    main(sys.argv[1:])
