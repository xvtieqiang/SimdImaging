"""Summarize the exploratory engine screen or apply the full paired resize retention criteria."""
import argparse
import json
import itertools
import math
import re
import statistics
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("directory", type=Path)
parser.add_argument("--exploratory", action="store_true", help="summarize a partial run without accepting it")
parser.add_argument("--engine-small", action="store_true", help="compare operators and chains without an acceptance verdict")
parser.add_argument("--reversed", type=Path, help="optional engine-small order control, 16 workers and opaque inputs")
parser.add_argument("--plan-control", type=Path, help="optional balanced blur-policy controls from the same build")
args = parser.parse_args()
if args.plan_control and not args.engine_small:
    parser.error("--plan-control requires --engine-small")
if args.reversed and not args.engine_small:
    parser.error("--reversed requires --engine-small")
screen = args.engine_small
protocol = "engine-small-v3-350ms-12x30ms-2children" if screen else "resize-isolated-v3-6paths-350ms-12x30ms-3children"
sizes = {(640, 360), (1280, 720), (1920, 1080), (3840, 2160)}
expected_paths = {"before-direct", "before-pipe", "after-direct", "after-pipe", "opencv-reuse", "opencv-allocate"}
expected_ops = {(name, n, d) for name in ("resize-bilinear", "resize-bicubic") for n, d in ((1, 2), (2, 3), (2, 1))}
expected_ops |= {(name, 1, 1) for name in ("gaussian-blur", "box-blur")}
screen_chains = {("blur-pair", 1, 1), ("blur-resize-blur", 1, 2)}
screen_opaque = screen_chains | {("point-pair", 1, 1), ("gaussian-blur", 1, 1), ("box-blur", 1, 1), ("resize-bicubic", 1, 2)}
docs = {}
fingerprints = set()
records = []
controls = {}
inputs = [(file, False) for file in sorted(args.directory.glob("*.json"))]
if args.reversed:
    inputs.extend((file, True) for file in sorted(args.reversed.glob("*.json")))
for file, swapped in inputs:
    match = re.fullmatch(r"(\d+)x(\d+)-d(\d+)-(opaque|mixed)-r(\d+)\.json", file.name)
    if not match:
        continue
    doc = json.loads(file.read_text(encoding="utf-8-sig"))
    key = (doc["width"], doc["height"], doc["degree"], doc["alpha"], int(match[5]))
    target = controls if swapped else docs
    if key != (int(match[1]), int(match[2]), int(match[3]), match[4], int(match[5])) or key in target:
        raise SystemExit("Duplicate or mislabeled configuration")
    # Archived v2 screens have only the forced/stepwise pair. Keep them readable without
    # silently mixing their timings or diagnostic shape into a v3 run.
    if screen and not docs and not swapped and doc["protocol"] == "engine-small-v2-350ms-12x30ms-2children":
        protocol = doc["protocol"]
    if screen and not docs and not swapped and doc["protocol"] == "engine-schedule-v1-350ms-12x30ms-2children":
        if not args.exploratory or not args.reversed or not args.plan_control:
            raise SystemExit("Schedule measurements require both orders and independent plan controls")
        protocol = doc["protocol"]
        screen_opaque.add(("blur-wide", 1, 1))
    legacy = protocol.startswith("engine-small-v2-")
    if doc["protocol"] != protocol or (screen and doc["acceptanceRun"]) or (
            not screen and not args.exploratory and not doc["acceptanceRun"]):
        raise SystemExit("Protocol mismatch or exploratory report")
    if not doc["avx2"] or doc["tieredCompilation"] != "0" or doc["openCvThreads"] != doc["degree"]:
        raise SystemExit("Wrong execution tier, JIT or OpenCV thread configuration")
    environment = {field: doc[field] for field in
        ("before", "after", "machine", "cpu", "os", "runtime", "openCv", "optimized", "processorCount")}
    environment["scheduleProfile"] = doc.get("scheduleProfile")
    if swapped:
        if not doc["before"] or not docs.get(key, {}).get("before"):
            raise SystemExit("Order controls require a corresponding paired measurement")
        environment["before"], environment["after"] = environment["after"], environment["before"]
    fingerprints.add(json.dumps(environment, sort_keys=True))
    ops = {(r["Name"], r["Numerator"], r["Denominator"]) for r in doc["rows"]}
    required = (screen_opaque if key[3] == "opaque" else screen_chains) if screen else expected_ops
    if ((screen or not args.exploratory) and ops != required) or len(ops) != len(doc["rows"]):
        raise SystemExit("Missing, duplicate or unexpected operations")
    for row in doc["rows"]:
        timings = {t["path"]: t for t in row["timings"]}
        paired = doc["before"] is not None
        plans = screen and row["Name"] in ("point-pair", "blur-pair", "blur-wide")
        paths = expected_paths if paired or not screen else expected_paths - {"before-direct", "before-pipe"}
        if screen and (plans or row["Name"] == "blur-resize-blur"):
            paths = paths | {"after-stream"} | ({"before-stream"} if paired else set())
        if plans:
            paths = paths | {"after-region"} | ({"before-region"} if paired else set())
            paths = paths | {"plan-fused", "plan-stepwise"}
            reports = row.get("planReports") or {}
            if not legacy and not swapped and (not row.get("regionSchedule") or not row.get("streamSchedule")):
                raise SystemExit("Missing stream or region schedule")
            if (not legacy and not swapped) or reports.get("automatic"):
                paths = paths | {"plan-auto"}
                if not reports.get("automatic"):
                    raise SystemExit("Missing automatic plan diagnostics")
            if not reports.get("fused") or not reports.get("stepwise") or (paired and not row.get("beforePlanReport")):
                raise SystemExit("Missing plan diagnostics")
        if screen and (plans or row["Name"] == "blur-resize-blur"):
            if row.get("streamBudget", 0) <= 0 or (paired and row.get("beforeStreamBudget", 0) <= 0):
                raise SystemExit("Missing stream budget")
        if set(timings) != paths or len(timings) != len(row["timings"]):
            raise SystemExit("Missing, duplicate or unexpected timing path")
        for timing in timings.values():
            if len(timing["samples"]) != 12 or any(s["ElapsedMs"] < 30 or s["Count"] < 1 for s in timing["samples"]):
                raise SystemExit("Missing rounds or insufficient continuous work")
        for field in (("beforeProfile", "afterProfile") if paired else ("afterProfile",)):
            if row["Name"].startswith("resize-") and row[field]["sha256"].lower() != row["sha256"].lower():
                raise SystemExit("Attribution output changed bytes")
        if swapped:
            # Only like-for-like paths have a counterpart. The plan probes here measure the old version.
            continue
        records.append(dict(width=key[0], height=key[1], degree=key[2], alpha=key[3], repeat=key[4],
            op=row["Name"], numerator=row["Numerator"], denominator=row["Denominator"], sha256=row["sha256"],
            cvSha256=row["cvSha256"], cvMae=row["cvMae"], cvMaxError=row["cvMaxError"],
            speedup=timings["before-pipe"]["medianMs"] / timings["after-pipe"]["medianMs"] if paired else None,
            directSpeedup=timings["before-direct"]["medianMs"] / timings["after-direct"]["medianMs"] if paired else None,
            beforeOverCv=timings["before-pipe"]["medianMs"] / timings["opencv-allocate"]["medianMs"] if paired else None,
            afterOverCv=timings["after-pipe"]["medianMs"] / timings["opencv-allocate"]["medianMs"],
            timings=timings, beforeProfile=row["beforeProfile"], afterProfile=row["afterProfile"],
            beforeDiagnostics=row["beforeDiagnostics"], afterDiagnostics=row["afterDiagnostics"]))
        if screen:
            records[-1].update(inputSha256=doc["inputSha256"], planReports=row["planReports"],
                streamBudget=row["streamBudget"], beforeStreamBudget=row["beforeStreamBudget"],
                beforePlanReport=row["beforePlanReport"], streamSchedule=row.get("streamSchedule"), regionSchedule=row.get("regionSchedule"),
                stepwiseOverAuto=timings["plan-stepwise"]["medianMs"] / timings["plan-auto"]["medianMs"] if "plan-auto" in timings else None,
                fusedOverAuto=timings["plan-fused"]["medianMs"] / timings["plan-auto"]["medianMs"] if "plan-auto" in timings else None,
                cvOverPipe=timings["opencv-allocate"]["medianMs"] / timings["after-pipe"]["medianMs"],
                cvReuseOverPipe=timings["opencv-reuse"]["medianMs"] / timings["after-pipe"]["medianMs"],
                streamSpeedup=timings["before-stream"]["medianMs"] / timings["after-stream"]["medianMs"] if "before-stream" in timings else None,
                regionSpeedup=timings["before-region"]["medianMs"] / timings["after-region"]["medianMs"] if "before-region" in timings else None,
                pipeOverDirect=timings["after-pipe"]["medianMs"] / timings["after-direct"]["medianMs"],
                stepwiseOverFused=timings["plan-stepwise"]["medianMs"] / timings["plan-fused"]["medianMs"] if plans else None)
    target[key] = doc
if not docs or len(fingerprints) != 1:
    raise SystemExit("No reports or differing binaries/machines/runtime")
expected_configs = {(w, h, d, a, r) for w, h in sizes for d in (1, 16) for a in ("opaque", "mixed") for r in range(3)}
if screen:
    expected_configs = {(w, h, d, a, r) for w, h in ((640, 360), (1920, 1080))
        for d, a in ((1, "opaque"), (16, "opaque"), (16, "mixed")) for r in range(2)}
complete = set(docs) == expected_configs
# Allow exactly the two-size, two-repeat paired slice when studying physical schedules.
# Never report it as the complete engine screen or relax the acceptance matrix.
paired_slice = {key for key in expected_configs if key[2:4] == (16, "opaque")}
if not complete and (not args.exploratory or screen and (set(docs) != paired_slice or not args.reversed)):
    raise SystemExit(f"Incomplete matrix: {len(docs)} children, expected {len(expected_configs)}")
if screen:
    if args.reversed and set(controls) != paired_slice:
        raise SystemExit("Incomplete or unexpected order control matrix")
    # The input and our serial reference must be independent of the requested worker count.
    references = {}
    for record in records:
        key = tuple(record[name] for name in ("width", "height", "alpha", "op", "numerator", "denominator"))
        hashes = (record["inputSha256"], record["sha256"])
        if references.setdefault(key, hashes) != hashes:
            raise SystemExit(f"Input or reference changed across degrees or repeats: {key}")

def gm(values):
    return math.exp(statistics.mean(math.log(v) for v in values))

def bounds(values):
    numbers = [v for v in values if v is not None]
    return [min(numbers), max(numbers)] if numbers else None

groups = []
for degree in (() if screen else (1, 16)):
    for op in ("resize-bilinear", "resize-bicubic"):
        selected = [r for r in records if r["degree"] == degree and r["op"] == op]
        if not selected:
            continue
        repeats = {str(i): gm(r["speedup"] for r in selected if r["repeat"] == i)
            for i in sorted({r["repeat"] for r in selected})}
        speedup = gm(r["speedup"] for r in selected)
        groups.append(dict(degree=degree, op=op, comparisons=len(selected), speedup=speedup,
            repeatSpeedups=repeats, beforeOverCv=gm(r["beforeOverCv"] for r in selected),
            afterOverCv=gm(r["afterOverCv"] for r in selected),
            passes=speedup >= 1.10 and len(repeats) == 3 and min(repeats.values()) >= 1.05))
config_records = {}
for r in records:
    key = tuple(r[field] for field in ("width", "height", "degree", "alpha", "op", "numerator", "denominator"))
    config_records.setdefault(key, []).append(r)
regressions = []
for config, readings in config_records.items():
    if len({r["sha256"] for r in readings}) != 1 or len({r["cvSha256"] for r in readings}) != 1:
        raise SystemExit(f"Output changed across children: {config}")
    if screen:
        if len({r["inputSha256"] for r in readings}) != 1:
            raise SystemExit(f"Input changed across children: {config}")
        # The two independent children must agree on the direction at the same size, degree and alpha.
        for path, metric in (("pipe", "speedup"), ("direct", "directSpeedup"), ("stream", "streamSpeedup"),
                             ("region", "regionSpeedup")):
            ratios = [r[metric] for r in readings if r[metric] is not None]
            if len(ratios) == 2 and max(ratios) < 1 / 1.05:
                regressions.append(dict(configuration=config, path=path, speedups=ratios, geometricMean=gm(ratios)))
        groups.append(dict(configuration=config,
            medianMs={path: bounds(r["timings"][path]["medianMs"] for r in readings) for path in readings[0]["timings"]},
            **{metric: bounds(r[metric] for r in readings) for metric in
               ("pipeOverDirect", "stepwiseOverFused", "stepwiseOverAuto", "fusedOverAuto", "afterOverCv", "speedup", "directSpeedup",
                "streamSpeedup", "regionSpeedup", "cvMae", "cvMaxError")}))
        continue
    ratios = [r["speedup"] for r in readings]
    if sum(r < 1 / 1.05 for r in ratios) >= 2:
        regressions.append(dict(configuration=config, speedups=ratios, geometricMean=gm(ratios)))
accepted = not screen and not args.exploratory and complete and len(groups) == 4 and all(g["passes"] for g in groups) and not regressions
report = dict(protocol=protocol, complete=complete, accepted=accepted, children=len(docs),
    verifiedOutputs=len(records), environment=json.loads(next(iter(fingerprints))), groups=groups,
    repeatableRegressions=regressions, records=records)
if screen:
    # A geometric mean gives equal weight to both sizes. Never mix thread limits or alpha policies.
    workloads = {}
    for r in records:
        workloads.setdefault((r["degree"], r["alpha"], r["op"]), []).append(r)
    report["workloads"] = []
    for (degree, alpha, op), readings in sorted(workloads.items()):
        ratios = {}
        for metric in ("speedup", "directSpeedup", "streamSpeedup", "regionSpeedup", "stepwiseOverFused", "stepwiseOverAuto", "fusedOverAuto",
                       "cvOverPipe", "cvReuseOverPipe"):
            if readings[0][metric] is not None:
                ratios[metric] = gm(r[metric] for r in readings)
        report["workloads"].append(dict(degree=degree, alpha=alpha, op=op, comparisons=len(readings), **ratios))
if controls:
    order = {}
    budgets = {}
    for key, control in controls.items():
        primary = docs[key]
        if primary["inputSha256"] != control["inputSha256"]:
            raise SystemExit(f"Order control input changed: {key}")
        for row in control["rows"]:
            op = row["Name"]
            original = next(r for r in primary["rows"] if r["Name"] == op)
            if any(row[field] != original[field] for field in ("sha256", "cvSha256")):
                raise SystemExit(f"Order control output changed: {key} {op}")
            if protocol.startswith("engine-schedule-") and any(t["path"] == "after-stream" for t in row["timings"]):
                # The reversed child calls the new assembly "before". Keep absolute byte counts
                # per shape, never average them across sizes or tolerate a change across repeats.
                identity = (*key[:4], op)
                pair = (original["beforeStreamBudget"], original["streamBudget"])
                reversed_pair = (row["streamBudget"], row["beforeStreamBudget"])
                if min(pair) <= 0 or pair != reversed_pair or budgets.setdefault(identity, pair) != pair:
                    raise SystemExit(f"Stream budget changed across orders or repeats: {identity}")
            ratios = order.setdefault(op, {})
            for sample, old, new, index in ((original, "before-", "after-", 0), (row, "after-", "before-", 1)):
                times = {t["path"]: t["medianMs"] for t in sample["timings"]}
                for path in ("direct", "pipe", "stream", "region"):
                    if old + path in times:
                        ratios.setdefault(path, ([], []))[index].append(times[old + path] / times[new + path])
                for path in ("opencv-allocate", "opencv-reuse"):
                    ratios.setdefault(path, ([], []))[index].append(times[path] / times[new + "pipe"])
    report["orderControl"] = dict(degree=16, alpha="opaque", children=len(controls),
        verifiedOutputs=sum(len(doc["rows"]) for doc in controls.values()),
        workloads={op: {path: dict(beforeFirst=gm(a), afterFirst=gm(b), both=gm(a + b))
                        for path, (a, b) in ratios.items()} for op, ratios in order.items()})
    if budgets:
        report["orderControl"]["streamBudgets"] = [dict(configuration=key, beforeBytes=old, afterBytes=new)
            for key, (old, new) in sorted(budgets.items())]
if args.plan_control:
    buckets = {}
    env = report["environment"]
    for file in args.plan_control.glob("*-box*-r*.json"):
        policy = json.loads(file.read_text(encoding="utf-8-sig"))
        w, h, d, a, radius, repeat = (policy[k] for k in ("width", "height", "degree", "alpha", "radius", "repeat"))
        run = docs.get((w, h, d, a, repeat))
        if (policy["protocol"] != "blur-policy-v1-350ms-18x50ms" or not run or d != 16 or radius not in (3, 12)
                or any(policy[k] != env[k] for k in ("machine", "runtime")) or policy["Fingerprints"] != env["after"]
                or policy.get("scheduleProfile") != env.get("scheduleProfile")
                or policy["inputSha256"] != run["inputSha256"]):
            raise SystemExit(f"Mismatched plan control: {file}")
        name = "blur-pair" if radius == 3 else "blur-wide"
        if (radius == 3 or protocol.startswith("engine-schedule-")) and policy["sha256"] != next(
                row["sha256"] for row in run["rows"] if row["Name"] == name):
            raise SystemExit(f"Different blur output: {file}")
        if sorted(map(tuple, policy["permutations"])) != list(itertools.permutations(range(3))):
            raise SystemExit(f"Unbalanced plan control: {file}")
        if [t["path"] for t in policy["timings"]] != ["plan-auto", "plan-fused", "plan-stepwise"]:
            raise SystemExit(f"Invalid policies: {file}")
        for t in policy["timings"]:
            if (len(t["samples"]) != 18 or any(x["ElapsedMs"] < 50 or x["Count"] < 1 for x in t["samples"])
                    or not t["report"]["groups"]):
                raise SystemExit(f"Incomplete policy timing: {file}")
        bucket = buckets.setdefault((w, h, a, radius), {})
        if repeat in bucket:
            raise SystemExit(f"Duplicate policy timing: {file}")
        bucket[repeat] = policy
    expected_policies = {(w, h, a, r) for w, h, _, a, _ in paired_slice for r in (3, 12)}
    if set(buckets) != expected_policies:
        raise SystemExit("Incomplete or unexpected plan controls")
    report["planControl"] = []
    for key, bucket in sorted(buckets.items()):
        if (set(bucket) != {0, 1} or bucket[0]["sha256"] != bucket[1]["sha256"]
                or bucket[0]["permutations"] != bucket[1]["permutations"][::-1]):
            raise SystemExit(f"Missing or inconsistent policy repeat: {key}")
        times = [[t["medianMs"] for t in run["timings"]] for run in (bucket[0], bucket[1])]
        automatic = bucket[0]["timings"][0]["report"]
        for t0, t1 in zip(bucket[0]["timings"], bucket[1]["timings"]):
            if t0["report"]["groups"] != t1["report"]["groups"]:
                raise SystemExit(f"Different layouts across policy repeats: {key}")
            rates = t0["report"].get("machineRates")
            if rates != t1["report"].get("machineRates"):
                raise SystemExit(f"Changed calibration across repeats: {key}")
            if env.get("scheduleProfile"):
                version, _, *encoded = env["scheduleProfile"].split(":")
                observed = []
                if rates and rates["Calibrated"]:
                    if version in ("v2", "v3"):
                        observed = [rates["WordCost"]]
                        for team in rates["Teams"]:
                            observed.extend(team[k] for k in ("Workers", "Tap", "Word", "Launch"))
                            if version == "v3":
                                observed.extend(team["Kernels"][k] for k in ("Contiguous", "Uniform", "Indexed",
                                    "Single", "Copy1", "Copy2", "Copy4", "Copy8", "Copy16"))
                    elif version == "v1":
                        observed = [rates[k] for k in ("WordCost", "Launch", "ComputeScale", "CopyScale")]
                if not observed or list(map(float, encoded)) != observed:
                    raise SystemExit(f"Wrong machine calibration: {key}")
            word_cost = rates["WordCost"] if rates else 1
            for group in t0["report"]["groups"]:
                interval = group.get("PrefixPrices")
                if interval and (interval["Lower"] > word_cost or interval["Upper"] is not None and interval["Upper"] < word_cost):
                    raise SystemExit(f"Selected price outside predicted interval: {key}")
        report["planControl"].append(dict(configuration=key, groups=automatic["groups"],
            peakBytes=automatic["estimate"]["PeakBytes"], medianMs=times,
            stepwiseOverFused=gm(step / fused for auto, fused, step in times),
            stepwiseOverAuto=gm(step / auto for auto, fused, step in times),
            fusedOverAuto=gm(fused / auto for auto, fused, step in times)))
(args.directory / "summary.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
print(json.dumps({k: v for k, v in report.items() if k != "records"}, indent=2))
if not screen and not args.exploratory and not accepted:
    raise SystemExit(1)
