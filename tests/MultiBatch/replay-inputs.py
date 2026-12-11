"""Replay recorded inputs in disposable real multiplayer clients, up to a witnessed board."""
import importlib
import json
import os
import re
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
batch = importlib.import_module("multi-batch")


class Recorded(batch.Coordinator):
    def __init__(self, *args):
        super().__init__(*args)
        self.progress = [0] * len(self.team)
        self.awaiting = None
        self.reached = None
        self.samples = []
        self.peak = 0
        self.warmup = 0
        self.native_checks = set()
        self.pending_menu_since = None
        self.opening_menu_enabled = False

    def verify_native_picks(self):
        # A forced single option can be resolved without a recorded HUD
        # selection. Require the independent game receipts from every seat.
        for owner in self.native_checks:
            net_id = 1 if owner == 1 else 998 + owner
            expected = list(record.get("opening_picks", {}).get(str(owner), []))
            expected += [cards for step in record["actions"] if step["actual"]["seat"] == owner
                         for cards in (step.get("picks") or [])]
            for client in range(len(self.team)):
                log = (self.work / str(client) / "game.log").read_text(encoding="utf8", errors="replace")
                rows = re.findall(rf"\[INFO\] Player {net_id} chose cards \[([^\]]*)\]", log)
                actual = [[card.strip() for card in row.split(",") if card.strip()] for row in rows]
                if actual != expected:
                    raise ValueError(f"Native selection mismatch P{owner} on client {client+1}: {actual} vs {expected}")

    def receive(self, event):
        kind = event["kind"]
        if kind == "action":
            seat = event["seat"]
            cursor = self.progress[seat]
            actual = event["detail"]["detail"]
            wanted = record["actions"][cursor]
            if actual["actual"] != wanted["actual"] or actual.get("actionRound") != wanted["actionRound"]:
                raise ValueError(f"Different move at {cursor+1}: {actual['actual']} vs {wanted['actual']}")
            if wanted.get("useRouteChoice") and wanted["actual"]["seat"] == seat + 1:
                if not actual.get("picks"):
                    raise ValueError(f"Missing observed selection at {cursor+1}")
            elif wanted["actual"]["seat"] == seat + 1 and (actual.get("picks") or []) != (wanted.get("picks") or []):
                if actual.get("picks") or not wanted.get("picks"):
                    raise ValueError(f"Selection differs at {cursor+1}")
                self.native_checks.add(seat + 1)
            self.progress[seat] += 1
            self.states[seat] = None
            self.changed = time.monotonic()
            return
        if kind in ("route-departure", "live_reconcile", "choice_departure"):
            # These inputs intentionally follow the archived fight, not today's recommendation.
            # The full event is still saved in actions.zip.
            return
        super().receive(event)

    def coordinate(self):
        if not self.battle or any(not s or "round" not in s["detail"] for s in self.states):
            return
        states = [s["detail"] for s in self.states]
        cursor = min(self.progress)
        now = time.monotonic()
        if cursor == 0 and self.awaiting is None and not self.opening_menu_enabled:
            choosing = [i+1 for i,state in enumerate(states) if state["openingChoice"] and state["menu"]]
            if choosing:
                recorded = record.get("opening_picks", {})
                picks = recorded.get(str(choosing[0])) if len(choosing) == 1 else None
                self.publish(None, {}, "opening", picks)
                self.opening_menu_enabled = True
                self.changed = now
        if self.awaiting == cursor and cursor < len(record["actions"]):
            step = record["actions"][cursor]
            chooser = step["actual"]["seat"] - 1
            if step.get("useRouteChoice") and states[chooser]["menu"]:
                if self.pending_menu_since is None:
                    self.pending_menu_since = now
                elif now - self.pending_menu_since > self.args.stall_seconds:
                    self.error("harness-error", {"reason": "route choice stalled at recorded move", "cursor": cursor})
            else:
                self.pending_menu_since = None
        if not states[0]["board"] or any(s["board"] != states[0]["board"] for s in states):
            return
        if cursor == 0 and self.awaiting is None:
            if states[0]["work"] > self.warmup:
                self.warmup = states[0]["work"]
                self.changed = now
            if self.warmup < record.get("warmup",0) and not states[0]["exhausted"] and not states[0]["memory"]:
                return
            print("opening work before replay",self.warmup,flush=True)
        if cursor == len(record["actions"]):
            if states[0]["round"] != record["round"]:
                return
            if "board" in record and any(state["physical"] != record["board"] for state in states):
                return
            if "witness" in record and any(state["board"] != record["witness"] for state in states):
                raise ValueError("The replay settled at a different board than the recorded witness.")
            if self.reached is None:
                self.reached = now
                print("Confirmed input prefix on all seats", self.progress, flush=True)
            self.peak = max(self.peak, states[0].get("liveVisits") or 0)
            if not self.samples or now-self.reached >= self.samples[-1][0]+1:
                self.samples.append([round(now-self.reached, 2),states[0].get("liveVisits"),states[0]["work"],states[0]["hold"]])
            if now - self.reached >= record.get("observe_seconds",18):
                self.verify_native_picks()
                result = {"warmup":self.warmup, "confirmed": self.progress, "samples": self.samples,
                          "matchedBoard": "board" in record or "witness" in record, "liveVisits": self.peak,
                          "nativePickChecks":sorted(self.native_checks),
                          "hold": states[0]["hold"], "plan": states[0]["plan"], "work": states[0]["work"]}
                batch.solo.write_json(self.case / "recorded.json", result)
                print(result, flush=True)
                settled_at_limit = (
                    record.get("allow_memory_plateau", False)
                    and all(state["memory"] and state["hold"] == "None" and state["plan"] for state in states)
                )
                if states[0]["hold"] == "Unverified" or not self.peak and not settled_at_limit:
                    self.error("unverified-position", result)
                self.outcomes = ["replayed"] * len(self.team)
            return
        if cursor != max(self.progress) or self.awaiting == cursor:
            return
        step = record["actions"][cursor]
        info = step["actual"]
        seat = info["seat"]-1
        if states[0]["round"] != step["actionRound"] or states[seat]["phase"] != "Play" and info["Kind"] != "undo":
            return
        if states[seat]["ready"] != (info["Kind"] == "undo"):
            return
        move = dict(Owner=1 if seat==0 else 999+seat,
                    Kind={"end":"EndTurn","undo":"Undo","potion":"Potion","card":"Card"}[info["Kind"]],
                    Source=info["cardOrPotion"], Slot=info["Slot"], Digest=info["cardState"],
                    Occurrence=0, Target=info["Target"])
        # Exercise the real route recommendation when reproducing a menu stall.
        # All other steps use the archived selection receipts.
        picks = None if step.get("useRouteChoice") else step.get("picks") or []
        self.publish(states[0]["board"],{seat:move},"undo" if info["Kind"]=="undo" else "recorded",picks)
        self.awaiting = cursor
        if cursor % 10 == 0:
            print("recorded move", cursor+1, info["cardOrPotion"], flush=True)


if __name__ == "__main__":
    record = json.loads(Path(sys.argv.pop(1)).read_bytes())
    os.environ["COOP_BATCH_REPLAY_INPUTS"] = "1"
    batch.Coordinator = Recorded
    sys.argv.extend(["--combat-only","--keep-trace"])
    raise SystemExit(batch.main())
