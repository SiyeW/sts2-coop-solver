"""Read host traces only. Do not mix game startup, active search and idle tails."""
import argparse
from datetime import datetime
import json
from pathlib import Path
import zipfile


def phase_summary(windows):
    """Inclusive totals, sorted separately by total and single-call duration."""
    totals = {}
    for window in windows:
        for name, entry in (window or {}).items():
            row = totals.setdefault(name, {})
            for key, value in entry.items():
                old = row.get(key, 0)
                row[key] = max(old, value) if key == "maxMs" else old + value
    def ranked(key):
        return sorted(totals, key=lambda name: -totals[name][key])
    return dict(byTotal={name: totals[name] for name in ranked("totalMs")},
                byPeak=ranked("maxMs")) if totals else None


def report(path, target=None):
    with zipfile.ZipFile(path) as data:
        events = [json.loads(line) for line in data.read("seat-1.jsonl").splitlines()]
    states = [e for e in events if e["kind"] == "state" and (e["detail"].get("work") or 0) > 0]
    samples = [e for e in events if e["kind"] == "frame-samples"]
    if not states or not samples:
        raise ValueError(f"No active search or frame samples in {path}")

    def timestamp(event):
        return datetime.fromisoformat(event["time"]).timestamp()

    first = timestamp(states[0])
    last = next((e for e in states if target and e["detail"]["work"] >= target), states[-1])
    end = timestamp(last)
    frames = []
    for event in samples:
        sample = event["detail"]
        pauses = {item["index"]: item for item in sample["pauses"]}
        t = timestamp(event) - sum(sample["frames"]) / 1000
        for index, ms in enumerate(sample["frames"]):
            t += ms / 1000
            if first <= t <= end:
                pause = pauses.get(index, {})
                frames.append((ms, pause.get("ms", 0), pause.get("solverMs"), pause))
    if not frames:
        raise ValueError(f"No frames during search in {path}")
    frames.sort(key=lambda f: -f[0])
    tracked = sum(f[0] for f in frames) / 1000
    long = [f for f in frames if f[0] >= 100]
    # Compare cumulative counters at two complete probe boundaries only.
    points = [e["detail"] for e in samples if first <= timestamp(e) <= end
              and e["detail"].get("allocated") is not None and e["detail"].get("visits") is not None]
    per_visit = None
    if len(points) >= 2 and points[-1]["visits"] > points[0]["visits"]:
        delta = points[-1]["allocated"] - points[0]["allocated"]
        per_visit = round(delta / (points[-1]["visits"] - points[0]["visits"]))
    result = json.loads((path.parent / "result.json").read_bytes())
    return dict(outcome=result["outcome"], errors=result["errors"],
                searchSeconds=round(end - first, 3), work=last["detail"]["work"],
                party=last["detail"]["openingParty"], frames=len(frames),
                measuredSeconds=round(tracked, 3), p99=round(frames[len(frames)//100][0], 2),
                worstMs=round(frames[0][0], 2), long100=len(long),
                long100PerSecond=round(len(long)/tracked, 3),
                gcPauseMs=round(sum(f[1] for f in frames), 2),
                long100SolverMs=[round(f[2], 2) if f[2] is not None else None for f in long],
                # CPU deltas are quantized by Windows. GC, wall and CPU overlap.
                phaseTotalsCompleteSearchWindows=phase_summary(
                    e["detail"].get("phaseTotals") for e in samples
                    if first <= timestamp(e) - e["detail"].get("elapsedMs", 0)/1000 and timestamp(e) <= end),
                phaseTotalsLong100=phase_summary(info.get("phaseCalls") for _, _, _, info in long),
                longFrames=[dict(frameMs=round(ms, 2), phaseCalls=info.get("phaseCalls"), **{
                    key: round(info[key], 2) for key in
                    ("solverMs", "solverCpuMs", "frameCpuMs", "gapMs", "drawMs", "gen2", "blockedSamples", "lockDelta", "mainAllocatedBytes")
                    if info.get(key) is not None}, pauseMs=round(gc, 2))
                    for ms, gc, _, info in long],
                peakManagedMiB=max(e["detail"]["managedMiB"] for e in states if timestamp(e) <= end),
                processAllocatedBytesPerVisit=per_visit)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archives", nargs="+", type=Path)
    parser.add_argument("--target", type=int, help="Stop at this visit count for fixed-work comparisons")
    args = parser.parse_args()
    print(json.dumps({str(path): report(path, args.target) for path in args.archives}, indent=2, ensure_ascii=False))
