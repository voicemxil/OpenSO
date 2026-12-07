#!/usr/bin/env python3
"""Summarise OPENSO_BENCH CSVs side by side.

    python3 compare.py upstream=up.csv openso=ours.csv [more=...]

Prints a Markdown table per zoom level. "cost" is update + draw + GPU wait for one frame: the work a
frame takes, whatever the build's frame cap. The first file is the baseline for the "vs" column.
"""
import sys


def load(path):
    meta, rows = {}, {}
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line.startswith("#"):
                key, _, value = line[1:].strip().partition("=")
                meta[key] = value
            elif line and not line.startswith("phase,"):
                phase, update, draw, gpu, interval = line.split(",")
                rows.setdefault(phase, []).append((float(update), float(draw), float(gpu), float(interval)))
    return meta, rows


def pct(sorted_values, p):
    return sorted_values[min(len(sorted_values) - 1, int(p / 100.0 * len(sorted_values)))]


def mean(values):
    return sum(values) / len(values)


def main():
    runs = []
    for arg in sys.argv[1:]:
        name, _, path = arg.partition("=")
        if not path:
            name, path = path or arg, arg
        runs.append((name, *load(path)))
    if not runs:
        sys.exit(__doc__)

    keys = ["runtime", "backend", "backbuffer", "default3d", "args", "entities", "lot_open_s", "gc",
            "alloc_mb", "working_set_mb", "managed_heap_mb", "gpu_wait_measured"]
    print("| | " + " | ".join(name for name, _, _ in runs) + " |")
    print("|---|" + "---|" * len(runs))
    for key in keys:
        print(f"| {key} | " + " | ".join(meta.get(key, "") for _, meta, _ in runs) + " |")

    sizes = {meta.get("backbuffer") for _, meta, _ in runs}
    if len(sizes) > 1:
        print("\n**Back buffers differ, so GPU cost is not like for like.**")

    phases = list(runs[0][2].keys())
    for phase in phases:
        print(f"\n### {phase}\n")
        print("| build | frames | paced fps | update ms | draw ms | gpu ms | cost mean | p50 | p95 | p99 | vs first |")
        print("|---|---|---|---|---|---|---|---|---|---|---|")
        base = None
        for name, _, rows in runs:
            frames = rows.get(phase)
            if not frames:
                continue
            cost = sorted(u + d + g for u, d, g, _ in frames)
            m = mean(cost)
            base = base if base is not None else m
            print(f"| {name} | {len(frames)} | {1000.0 / mean([f[3] for f in frames]):.1f} | "
                  f"{mean([f[0] for f in frames]):.2f} | {mean([f[1] for f in frames]):.2f} | "
                  f"{mean([f[2] for f in frames]):.2f} | {m:.2f} | {pct(cost, 50):.2f} | {pct(cost, 95):.2f} | "
                  f"{pct(cost, 99):.2f} | {m / base:.2f}x |")


if __name__ == "__main__":
    main()
