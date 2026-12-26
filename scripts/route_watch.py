"""Host HUD observations. Keep short spikes as evidence, never count them as sustained errors."""
class RouteWatch:
    def __init__(self):
        self.battle = self.best = None
        self.pending = {}
        self.awaiting_record = None

    def receive(self, event, now):
        battle, kind, d = event["battle"], event["kind"], event["detail"]
        if battle != self.battle:
            self.__init__()
            self.battle = battle
        action = d.get("detail", {}) if kind == "action" else {}
        if (kind in ("route-departure", "choice_departure", "early_end_departure")
                or action.get("rejected") or action.get("followed") is False):
            self.best = None
            self.pending.clear()
        if action.get("actual", {}).get("Kind") == "undo":
            self.awaiting_record = None
        if action.get("followed") is False and action.get("actionId") is not None:
            self.awaiting_record = (action["actionId"], now)
        if kind != "state":
            return
        # An action receipt precedes the HUD refresh. The old numbers can still
        # appear on the new board until the host publishes its battle record.
        if self.awaiting_record and "deviations" in d:
            action_id, started = self.awaiting_record
            if action_id not in d["deviations"]:
                if now - started < 2:
                    return
                yield True, "missing-deviation-record", dict(battle=battle, actionId=action_id)
            self.awaiting_record = None
        if d.get("diverged"):
            self.best = None
        if (d.get("diverged") or d.get("hidden") or d.get("settling") or
                d.get("hold") not in (None, "None") or not d.get("idle") or
                not d.get("live") or not d.get("board")):
            self.pending.clear()
            return
        current = {key:d.get(key) for key in ("round","board","liveOutcome","liveLoss",
                    "liveGoal","openingLoss","openingGoal","openingOutcome","plan","liveVisits")}
        conditions = {}
        loss = current["liveLoss"]
        if self.best and (not current["plan"] or current["liveOutcome"] not in ("胜","败")):
            conditions["live-route-missing"] = 3
        elif current["liveOutcome"] == "败" and self.best:
            conditions["unmarked-win-to-loss"] = 2
        elif current["plan"] and current["liveOutcome"] == "胜" and loss is not None:
            if self.best and self.best["liveGoal"] == current["liveGoal"] and loss > self.best["liveLoss"]:
                conditions["unmarked-loss-increase"] = 2
            else:
                self.best = current
            if (current["openingOutcome"] == "胜" and current["openingLoss"] is not None
                    and current["openingGoal"] == current["liveGoal"] and current["openingLoss"] > loss):
                conditions["opening-higher-loss"] = 3
        for key in list(self.pending):
            if key not in conditions or self.pending[key][1] != current["board"]:
                del self.pending[key]
        for key, delay in conditions.items():
            if key not in self.pending:
                self.pending[key] = [now, current["board"], False, self.best]
                yield False, key, dict(battle=battle, previous=self.best, current=current)
            start, _, reported, previous = self.pending[key]
            if not reported and now - start >= delay:
                self.pending[key][2] = True
                yield True, key, dict(battle=battle, previous=previous, current=current, seconds=now-start)


class MidRoundWatch:
    """Count confirmed card/potion sequences bracketed by comparable HUD samples."""
    def __init__(self):
        self.checked = self.end_checks = 0
        self.ends = False
        self.last = None
        self.inputs = []

    def receive(self, event):
        kind, d = event["kind"], event["detail"]
        if kind in ("battle-start", "battle-end", "route-departure", "choice_departure",
                    "early_end_departure") or (kind == "state" and d.get("diverged")):
            self.last = None
            self.inputs.clear()
        if kind == "action":
            a = d["detail"]
            actual = a["actual"]
            if a.get("followed") is not True or a.get("rejected") or actual["Kind"] not in ("card", "potion", "end"):
                self.last = None
                self.inputs.clear()
            elif self.last is not None:
                if not self.inputs:
                    self.ends = False
                self.ends |= actual["Kind"] == "end"
                self.inputs.append(a["actionId"])
            return
        if (kind != "state" or not d.get("live") or not d.get("board") or not d.get("idle")
                or d.get("hidden") or d.get("settling") or d.get("diverged")
                or d.get("hold") not in (None, "None") or d.get("liveLoss") is None
                or d.get("liveOutcome") not in ("\u80dc", "\u8d25")):
            return
        key = (event["battle"], d["round"], d.get("liveGoal"))
        prev = self.last
        if prev and prev[0] == key and self.inputs and prev[1] == d["board"]:
            return
        self.last = (key, d["board"], d["liveLoss"]) if d["liveOutcome"] == "\u80dc" else None
        inputs, self.inputs = self.inputs, []
        if not prev or not inputs:
            return
        battle, number, goal = prev[0]
        if self.ends:
            if battle != key[0] or goal != key[2] or key[1] not in (number, number + 1):
                return
            self.end_checks += 1
        elif prev[0] == key:
            self.checked += 1
        else:
            return
        if not self.last or d["liveLoss"] > prev[2]:
            return dict(battle=key[0], round=key[1], previousRound=number, includesEnd=self.ends,
                        actions=inputs, before=prev[2], after=d["liveLoss"],
                        outcome=d["liveOutcome"], time=event["time"])
