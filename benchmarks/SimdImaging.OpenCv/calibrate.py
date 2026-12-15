"""Combine three independent schedule-probes-v4 runs without reading benchmark results."""
import argparse
import json
import math
from pathlib import Path
from statistics import median


def load_probes(files, protocol):
    if len({path.resolve() for path in files}) != 3:
        raise ValueError("Expected three distinct probe files")
    runs = [json.loads(path.read_text(encoding="utf-8-sig")) for path in files]
    first = runs[0]
    machine, degree = first["machine"], first["degree"]
    if degree < 1 or first["protocol"] != protocol:
        raise ValueError(f"Expected {protocol}")
    teams = [1]
    while teams[-1] < degree:
        teams.append(min(degree, teams[-1] * 2))
    for run in runs:
        if any(run[k] != first[k] for k in ("protocol", "machine", "degree", "bytes", "iterations", "lanes")):
            raise ValueError("Probe machine, runtime, SIMD tier or workload changed")
    return machine, teams, runs


def locality(files):
    """Return copy-time ratios only. This report cannot be passed to the scheduler."""
    machine, teams, runs = load_probes(files, "schedule-locality-v1")
    sizes = [1 << i for i in range(20, 26)]
    expected = {(p, n, i) for p in teams for n in sizes for i in range(9)}
    prices = []
    for run in runs:
        samples = {(r["workers"], r["size"], r["round"]): r["copyNs"] - r["launchNs"] for r in run["raw"]}
        if len(run["raw"]) != len(expected) or samples.keys() != expected or not all(map(math.isfinite, samples.values())):
            raise ValueError("Missing, duplicate or invalid copy samples")
        prices.append({(p, n): median(samples[p, n, i] for i in range(9)) / (n / 2) for p in teams for n in sizes})
    rows = []
    for p in teams:
        for n in sizes:
            # Never clip a negative net duration into an apparent speedup.
            valid = all(min(t[p, n], t[p, sizes[-1]]) > 0 for t in prices)
            ratios = [t[p, n] / t[p, sizes[-1]] for t in prices] if valid else []
            rows.append(dict(workers=p, bytes=n, ratios=ratios, median=median(ratios) if valid else None))
    return json.dumps(dict(machine=machine, referenceBytes=sizes[-1], rows=rows), indent=2)


def combine(files):
    machine, teams, runs = load_probes(files, "schedule-probes-v4")
    for run in runs:
        if [t["workers"] for t in run["raw"]] != teams:
            raise ValueError("Missing probe team")
        for team in run["raw"]:
            if len(team["copies"]) != 5:
                raise ValueError("Missing capacity samples")
            for i, samples in enumerate(team["copies"]):
                team[f"copy{i}"] = samples
            count = run["iterations"] // team["workers"] * team["workers"]
            if count != team["count"]:
                raise ValueError("Inconsistent visit count")
            counts = dict(arithmeticNs=count * 2 * run["lanes"], copyNs=run["bytes"] // 2,
                          contiguous=count * run["lanes"], uniform=count * 4, indexed=count * 4,
                          paired=count * 8, single=count)
            counts.update({f"copy{i}": 1 << (19 + i) for i in range(5)})
            for name in ("launchNs", *counts):
                values = team[name]
                if len(values) != 9 or not all(map(math.isfinite, values)) or min(values) <= 0:
                    raise ValueError(f"Invalid probe samples for {name}")
            launch = min(team["launchNs"])
            for name, visits in counts.items():
                team[name] = (min(team[name]) - launch) / visits
                if team[name] <= 0 and not name.startswith("copy"):
                    raise ValueError(f"Unresolved primitive {name}")
            team["nsPerTap"] = team["arithmeticNs"]
            team["nsPerWord"] = team["copyNs"]
            team["launchNs"] = launch
            if team["nsPerWord"] <= 0:
                raise ValueError("Unresolved sustained copy")

    # The minimum of nine interleaved throughput windows estimates a rate ceiling.
    # Normalize inside each process before taking the median across processes.
    def relative(run, index, metric, baseline):
        return run["raw"][index][metric] / run["raw"][0][baseline]

    def coefficient(index, metric, baseline):
        return median(relative(run, index, metric, baseline) for run in runs)

    rates = ["v4", machine, coefficient(0, "nsPerWord", "nsPerTap")]
    for i, workers in enumerate(teams):
        tap = max(1 / workers, coefficient(i, "nsPerTap", "nsPerTap"))
        word = max(1 / workers, coefficient(i, "nsPerWord", "nsPerWord"))
        launch = coefficient(i, "launchNs", "nsPerTap") if i else 0
        rates.extend((workers, tap, word, launch))
        for name in ("contiguous", "uniform", "indexed", "paired", "single"):
            rates.append(max(coefficient(0, name, "nsPerTap") / workers, coefficient(i, name, "nsPerTap")))
        for n in range(5):
            metric = f"copy{n}"
            # An unresolved small copy is charged at the sustained rate, never zero.
            samples = [relative(run, i, metric, "nsPerWord") for run in runs]
            rates.append(median(samples) if min(samples) > 0 else word)

    return ":".join(map(str, rates))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--locality", action="store_true", help="report capacity sensitivity without generating a profile")
    parser.add_argument("probes", nargs=3, type=Path)
    try:
        args = parser.parse_args()
        print(locality(args.probes) if args.locality else combine(args.probes))
    except (OSError, KeyError, TypeError, ValueError) as error:
        parser.error(str(error))
