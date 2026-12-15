"""Summarize isolated memory-sample.patch output. Payload ratios are local to each sample."""
import csv
import json
from pathlib import Path
import sys

FIELDS = "ms heap packed nodesBytes ttBytes labels nodes turnNodes teams seats total distinct unique phase rented staging".split()


def report(path):
    samples = []
    with path.open(encoding="ascii") as data:
        for row in csv.reader(data):
            if len(row) != len(FIELDS):  # May be reading the last line while it is being written.
                continue
            sample = dict(zip(FIELDS, map(int, row)))
            assert 0 <= sample["unique"] <= sample["distinct"] <= sample["total"]
            assert sample["phase"] in (0, 1) and sample["rented"] >= sample["packed"]
            samples.append(sample)
    if not samples:
        return None
    peak = max(samples, key=lambda s:s["heap"])
    totals = {k:sum(s[k] for s in samples) for k in ("total","distinct","unique")}
    return {
        "file": str(path), "samples": len(samples), "peakSample": peak,
        "samplesMain": sum(s["phase"]==0 for s in samples),
        "samplesDeferred": sum(s["phase"]==1 for s in samples),
        "peakSampledBytes": {k:max(s[k] for s in samples) for k in ("nodesBytes","ttBytes","packed","rented","staging")},
        "sharedFraction": 1 - totals["distinct"]/totals["total"] if totals["total"] else None,
        "duplicateFractionAmongDistinct": 1 - totals["unique"]/totals["distinct"] if totals["distinct"] else None,
    }


if __name__ == "__main__":
    for arg in sys.argv[1:]:
        root = Path(arg)
        for path in ([root] if root.is_file() else root.rglob("memory.csv")):
            print(json.dumps(report(path),ensure_ascii=False))
