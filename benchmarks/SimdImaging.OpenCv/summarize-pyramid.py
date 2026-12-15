import argparse
import json
import math
import statistics
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("directory", type=Path)
parser.add_argument("--partial", action="store_true")
args = parser.parse_args()
root = args.directory
expected = {(w, h, op, r) for w, h in ((640, 360), (1280, 720), (1920, 1080))
            for op in ("ll", "fusion") for r in (0, 1)}
records = []
environments = set()
seen = set()
for path in sorted((root / "timings").glob("*.json")):
    raw = path.read_bytes()
    if not raw and args.partial:
        continue
    doc = json.loads(raw.decode("utf-16") if raw.startswith(b"\xff\xfe") else raw.decode("utf-8-sig"))
    repeat = int(path.stem.rsplit("-r", 1)[1])
    key = (doc["width"], doc["height"], doc["op"], repeat)
    if key in seen or key not in expected or path.name != f"{key[0]}x{key[1]}-{key[2]}-r{repeat}.json":
        raise SystemExit("Duplicate, unexpected or mislabeled configuration")
    seen.add(key)
    if doc["protocol"] != "pyramid-fullpath-paired-v1-five-rounds" or doc["tiered"] != "0" or not doc["avx2"]:
        raise SystemExit("Wrong execution protocol")
    if len(doc["samples"]) != 2 or any(len(v) != 5 or any(x <= 0 or not math.isfinite(x) for x in v)
                                       for v in doc["samples"]):
        raise SystemExit("Missing or invalid timing rounds")
    if len(doc["allocations"]) != 2 or any(len(v) != 5 for v in doc["allocations"]):
        raise SystemExit("Missing allocation readings")
    environments.add(json.dumps({k: doc[k] for k in ("machine", "cpu", "os", "runtime", "before", "after")}, sort_keys=True))
    before, after = map(statistics.median, doc["samples"])
    records.append(dict(width=doc["width"], height=doc["height"], op=doc["op"], repeat=repeat,
        beforeMs=before, afterMs=after, speedup=before / after, sha256=doc["sha256"],
        beforeBinary=doc["before"], afterBinary=doc["after"], samples=doc["samples"], allocations=doc["allocations"]))
if not records or len(environments) != 1:
    raise SystemExit("No reports or differing binaries/machines/runtime")
for width, height, op in {(r["width"], r["height"], r["op"]) for r in records}:
    selected = [r for r in records if (r["width"], r["height"], r["op"]) == (width, height, op)]
    if len({r["sha256"] for r in selected}) != 1:
        raise SystemExit("Output bytes changed between repeats")

def gm(values):
    return math.exp(statistics.mean(math.log(v) for v in values))

groups = []
for op in ("ll", "fusion"):
    selected = [r for r in records if r["op"] == op]
    if selected:
        groups.append(dict(op=op, speedup=gm(r["speedup"] for r in selected),
            repeatSpeedups={str(i): gm(r["speedup"] for r in selected if r["repeat"] == i)
                for i in (0, 1) if any(r["repeat"] == i for r in selected)}))
complete = seen == expected
summary = dict(complete=complete, children=len(records), environment=json.loads(next(iter(environments))),
    groups=groups, records=records)
(root / "paired-summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
print(json.dumps({k: v for k, v in summary.items() if k != "records"}, indent=2))
for record in records:
    print(f"{record['width']}x{record['height']} {record['op']} r{record['repeat']}: "
          f"{record['beforeMs']:.3f} -> {record['afterMs']:.3f} ms, {record['speedup']:.3f}x")
if not complete and not args.partial:
    raise SystemExit("Incomplete matrix")
