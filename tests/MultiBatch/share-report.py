"""Measure local multi-batch --keep-trace timing. All peers must share one clock."""
import argparse
from collections import defaultdict
from datetime import datetime
import json
from math import ceil
from pathlib import Path
from statistics import median
from zipfile import ZipFile


def records(archive, name):
    with archive.open(name) as src:
        for line in src:
            if b'"share_' not in line:
                continue
            event = json.loads(line)
            if event["kind"] not in ("share_send", "share_receive", "share_apply", "share_display"):
                continue
            row = event["data"]
            key = row["Sequence"], row["PlanVersion"], row["Round"]
            yield datetime.fromisoformat(event["time"]), key, event["kind"], row


def summary(values):
    values = sorted(values)
    return dict(median=round(median(values), 2), p95=round(values[ceil(.95 * len(values)) - 1], 2),
                maximum=round(values[-1], 2))


def report(path):
    with ZipFile(path) as archive:
        # Sequence numbers start over each battle. A send replaces the previous
        # sequence, and only this guest's own receive/apply can complete it.
        host = list(records(archive, "route-0.jsonl"))
        for name in sorted(archive.namelist()):
            if not name.startswith("route-") or name == "route-0.jsonl":
                continue
            pending = {}
            timings = defaultdict(list)
            received = applied = displayed = 0
            for time, key, kind, row in sorted(host + list(records(archive, name)), key=lambda r: r[0]):
                if kind == "share_send":
                    pending[key] = [time] if row["full"] else []
                    continue
                times = pending.get(key)
                if not times:
                    continue
                if kind == "share_receive" and len(times) == 1:
                    times.append(time)
                    received += 1
                elif kind == "share_apply" and len(times) == 2:
                    times.append(time)
                    applied += 1
                elif kind == "share_display" and len(times) == 3:
                    displayed += 1
                    sent, arrival, apply = pending.pop(key)
                    if not row["current"]:
                        continue
                    for stage, delta in (("send_to_receive", arrival - sent), ("receive_to_apply", apply - arrival),
                                         ("apply_to_hud", time - apply), ("total", time - sent)):
                        timings[stage].append(delta.total_seconds() * 1000)
            yield dict(trace=str(path), guest=name, full_received=received, full_applied=applied,
                       full_hud_updates=displayed, current_samples=len(timings["total"]),
                       milliseconds={k: summary(v) for k, v in timings.items() if v})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("paths", type=Path, nargs="+")
    for root in parser.parse_args().paths:
        for archive in ([root] if root.is_file() else sorted(root.rglob("actions.zip"))):
            with ZipFile(archive) as z:
                if "route-0.jsonl" not in z.namelist():
                    continue
            for guest in report(archive):
                print(json.dumps(guest, ensure_ascii=False))
