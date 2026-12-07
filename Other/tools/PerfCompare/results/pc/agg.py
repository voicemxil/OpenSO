#!/usr/bin/env python3
"""Aggregate PerfCompare CSVs across repeats. Usage: agg.py <resultsdir> <tag>:<cfg>[,<cfg>] ...
Prints a markdown table per zoom phase: mean over repeats of per-run means, with min..max of the run cost means."""
import sys, os, glob, statistics as st


def load(path):
    meta, rows = {}, {}
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line.startswith("#"):
                k, _, v = line[1:].strip().partition("=")
                meta[k] = v
            elif line and not line.startswith("phase,"):
                p, u, d, g, i = line.split(",")
                rows.setdefault(p, []).append((float(u), float(d), float(g), float(i)))
    return meta, rows


def pct(s, p):
    return s[min(len(s) - 1, int(p / 100.0 * len(s)))]


def main():
    root = sys.argv[1]
    specs = []
    for a in sys.argv[2:]:
        tag, _, cfgs = a.partition(":")
        for c in cfgs.split(","):
            specs.append((tag, c))
    out = {}
    for tag, cfg in specs:
        files = sorted(glob.glob(os.path.join(root, tag, f"{cfg}-{tag}-r*.csv")))
        runs = [load(f) for f in files]
        out[(tag, cfg)] = runs
    for phase in ("near", "medium", "far"):
        print(f"\n### {phase}\n")
        print("| set | cfg | runs | backbuffer | paced fps | update ms | draw ms | gpu ms | cost mean | cost p50 | p95 | p99 | run-to-run (min..max cost) |")
        print("|---|---|---|---|---|---|---|---|---|---|---|---|---|")
        for (tag, cfg), runs in out.items():
            if not runs:
                continue
            per = []
            for meta, rows in runs:
                fr = rows.get(phase)
                if not fr:
                    continue
                cost = sorted(u + d + g for u, d, g, _ in fr)
                per.append(dict(
                    fps=1000.0 / st.mean(f[3] for f in fr), u=st.mean(f[0] for f in fr), d=st.mean(f[1] for f in fr),
                    g=st.mean(f[2] for f in fr), m=st.mean(cost), p50=pct(cost, 50), p95=pct(cost, 95), p99=pct(cost, 99)))
            if not per:
                continue
            mean = lambda k: st.mean(x[k] for x in per)
            ms = [x["m"] for x in per]
            bb = runs[0][0].get("backbuffer", "")
            print(f"| {tag} | {cfg} | {len(per)} | {bb} | {mean('fps'):.0f} | {mean('u'):.3f} | {mean('d'):.3f} | {mean('g'):.3f} | "
                  f"{mean('m'):.3f} | {mean('p50'):.3f} | {mean('p95'):.3f} | {mean('p99'):.3f} | {min(ms):.3f}..{max(ms):.3f} |")
    print("\n### run metadata (mean over repeats)\n")
    print("| set | cfg | runtime | backend (header) | gpu_wait_measured | lot_open_s | alloc_mb | managed_heap_mb | working_set_mb | gc (gen0/1/2 last run) |")
    print("|---|---|---|---|---|---|---|---|---|---|")
    for (tag, cfg), runs in out.items():
        if not runs:
            continue
        def mm(k):
            v = [float(m.get(k, 0) or 0) for m, _ in runs]
            return f"{st.mean(v):.1f}"
        m0 = runs[0][0]
        print(f"| {tag} | {cfg} | {m0.get('runtime','')} | {m0.get('backend','')} | {m0.get('gpu_wait_measured','')} | {mm('lot_open_s')} | {mm('alloc_mb')} | {mm('managed_heap_mb')} | {mm('working_set_mb')} | {runs[-1][0].get('gc','')} |")


main()
