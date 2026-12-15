"""Run local ENet games with one isolated observer and local model per seat."""

import argparse
import contextlib
import copy
import ctypes
import datetime as dt
import hashlib
import importlib
import itertools
import json
import os
import random
import shutil
import socket
import subprocess
import time
import zipfile
from pathlib import Path

solo = importlib.import_module("solo-batch")
ROOT = solo.ROOT
ERRORS = solo.ERRORS | {
    "capture_rejected", "choice_departure", "hud-search-error", "route-departure",
    "desync", "client-exit", "stalled", "timeout",
}


def create_seat(args, case, work, index, team, seed, port, probe, processes, logs):
    args = copy.copy(args)
    args.combat_only = args.combat_only or index >= args.ai_seats
    folder = work / str(index)
    account = 1 if index == 0 else 999 + index
    role = team[index]
    endpoint = solo.free_port()
    game, user, local, temp = solo.stage_game(args, folder, endpoint, probe, account)
    profile = user / "default" / str(account)
    for branch in ("profile1", "modded/profile1"):
        solo.write_json(
            profile / branch / "saves/progress.save",
            {
                "schema_version": 24,
                "enable_ftues": False,
                "unique_id": f"COOPLOCAL{account}",
                "max_multiplayer_ascension": 10,
                "preferred_multiplayer_ascension": args.ascension,
            },
        )
    solo.write_json(
        game / "mp_names.json",
        [{"net_id": 1 if i == 0 else 999 + i, "name": f"P{i + 1}"} for i in range(len(team))],
    )
    if args.resume and index == 0:
        shutil.copy2(args.resume, profile / "modded/profile1/saves/current_run_mp.save")
    trace = folder / "events.jsonl"
    env = dict(
        os.environ,
        APPDATA=str(user.parent),
        LOCALAPPDATA=str(local),
        TEMP=str(temp),
        TMP=str(temp),
        COOP_BATCH_MODE=args.mode,
        COOP_BATCH_LOCAL_MENUS=str(int(args.local_menus or (args.combat_only and not args.resume))),
        COOP_BATCH_COMBAT_ONLY=str(int(args.combat_only)),
        COOP_BATCH_FRAME_SAMPLES=str(int(args.benchmark_seconds>0 or args.render_host)),
        COOP_BATCH_BENCH_IDLE=str(int(args.benchmark_idle)),
        COOP_BATCH_WATCH_HEAP=str(int(os.getenv("COOP_SOAK_RESERVE")=="1" and not args.benchmark_seconds)),
        COOP_BATCH_RESUME=str(int(bool(args.resume))),
        COOP_BATCH_EVENTS=str(trace),
        COOP_BATCH_MEMORY_FILE=str(case / "memory.csv") if index == 0 else "",
        COOP_BATCH_TEAM=",".join(team),
        COOP_BATCH_INDEX=str(index),
        COOP_BATCH_SEED=seed,
        COOP_BATCH_ASCENSION=str(args.ascension),
        COOP_BATCH_PORT=str(port),
        COOP_BATCH_COMMAND=str(work / "command.json"),
        COOP_BATCH_CHARACTER=role,
        COOP_BATCH_CATALOG=str(game / "mods/SpireAdvisor/vocab/catalog.json"),
        COOP_BATCH_ADVISOR_SEED=f"{seed}:{index}:{role}:A{args.ascension}",
        COOP_BATCH_ADVISOR_TRACE=str(case / f"advisor-{index + 1}.jsonl"),
        OMP_NUM_THREADS="1",
        MKL_NUM_THREADS="1",
        PYTHONDONTWRITEBYTECODE="1",
        PYTHONUTF8="1",
    )
    server = None
    if not args.combat_only:
        server = start_advisor(
            args, game / "mods/SpireAdvisor", env, folder, role, endpoint, index, processes, logs
        )
    command = [
        str(game / "SlayTheSpire2.exe"),
        *(["--rendering-method", "gl_compatibility", "--resolution", "960x540"]
          if args.render_host and index == 0 else ["--headless"]),
        "--audio-driver",
        "Dummy",
        "--force-steam",
        "off",
        "-fastmp",
        ("load" if args.resume else "host_standard") if index == 0 else "join",
        "-clientId",
        str(account),
        "--max-fps",
        "60",
        "--log-file",
        str(folder / "game.log"),
    ]
    client = processes.start(
        command,
        cwd=game,
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=logs.enter_context((folder / "native-stderr.log").open("wb")),
        creationflags=subprocess.CREATE_NO_WINDOW | subprocess.BELOW_NORMAL_PRIORITY_CLASS,
    )
    if index == 0:
        wait_for_host(client, trace)
    return client, server, trace


def start_advisor(args, mod, env, folder, role, endpoint, index, processes, logs):
    server_log = logs.enter_context((folder / "server.log").open("wb"))
    server = processes.start(
        [
            str(args.inference_python),
            "-B",
            "-u",
            str(mod / "server/advisor_server.py"),
            "--host",
            "127.0.0.1",
            "--port",
            str(endpoint),
            "--device",
            "cpu",
            "--ckpt",
            str(args.weights[role]),
            "--vocab-dir",
            str(mod / "vocab"),
        ],
        cwd=mod,
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=server_log,
        stderr=subprocess.STDOUT,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    deadline = time.monotonic() + 65
    while time.monotonic() < deadline and server.poll() is None:
        try:
            with socket.create_connection(("127.0.0.1", endpoint), timeout=0.2):
                break
        except OSError:
            time.sleep(0.2)
    else:
        raise RuntimeError(f"P{index + 1} Advisor server failed")
    return server


def wait_for_host(client, trace):
    deadline = time.monotonic() + 70
    while client.poll() is None and time.monotonic() < deadline:
        if trace.exists():
            text = trace.read_text(encoding="utf8")
            if '"kind":"harness-error"' in text:
                raise RuntimeError(text[-1600:])
            if '"kind":"listening"' in text:
                return
        time.sleep(0.2)
    raise RuntimeError("Host did not reach the local lobby")


def events(path, offset):
    if not path.exists():
        return
    with path.open("rb") as stream:
        stream.seek(offset)
        while raw := stream.readline():
            if not raw.endswith(b"\n"):
                break
            yield stream.tell(), json.loads(raw)


class ProcessMemory(ctypes.Structure):
    _fields_ = [("cb", ctypes.c_uint32), ("faults", ctypes.c_uint32)] + [
        (name, ctypes.c_size_t) for name in
        "peakWorking working peakPaged paged peakNonpaged nonpaged pagefile peakPagefile private".split()
    ]


def measure_clients(clients, states, checkpoint, battle):
    # Sample game processes together. Their private commit and working sets overlap
    # with the managed heap, so never add heap counters to these values.
    readings = []
    for (client, _, _), event in zip(clients, states):
        data = ProcessMemory()
        data.cb = ctypes.sizeof(data)
        if not ctypes.windll.psapi.GetProcessMemoryInfo(
            ctypes.c_void_p(int(client._handle)), ctypes.byref(data), data.cb
        ):
            return
        detail = event["detail"] if event and event["battle"] == battle else {}
        readings.append(dict(privateMiB=data.private >> 20, workingMiB=data.working >> 20,
                             managedMiB=detail.get("managedMiB"), committedMiB=detail.get("committedMiB")))
    total = sum(x["privateMiB"] for x in readings)
    if total > checkpoint.get("peakGamePrivateMiB", 0):
        checkpoint.update(peakGamePrivateMiB=total, seatsAtPeak=readings,
                          sampledAtMs=time.time_ns() // 1_000_000)


def soak_heap_pressure(host):
    # The isolated game has a hard managed heap limit independent of tree size.
    # Only begin playback early if the solver already has a usable plan.
    if not host.get("plan") or not host.get("work") or os.getenv("COOP_SOAK_RESERVE") != "1":
        return False
    pressure = os.getenv("COOP_SOAK_PRESSURE")
    if pressure and Path(pressure).is_file():
        return True
    limit = int(os.getenv("DOTNET_GCHeapHardLimit") or "0", 16) >> 20
    return limit > 0 and (host.get("managedMiB", 0) * 10 >= limit * 7 or
                          host.get("committedMiB", 0) * 10 >= limit * 8)


class Coordinator:
    def __init__(self, args, case, work, team, seed):
        self.args, self.case, self.work = args, case, work
        self.team, self.seed = team, seed
        self.random = random.Random(seed)
        self.states = [None] * len(team)
        self.finished = [0] * len(team)
        self.outcomes = [None] * len(team)
        self.battle = self.sequence = self.pending = 0
        self.last_board = None
        self.started = self.changed = time.monotonic()
        self.problems = []
        self.battles = []
        self.issued = set()
        self.graph_errors = set()
        self.injections = set()
        self.hud_seen = set()
        self.deadline = 0
        self.expected = set()
        self.last_decisions = [None] * len(team)
        self.stress = None
        self.observed = {}
        self.observed_by = {}
        self.action_picks = {}
        self.decisions = [{} for _ in team]
        self.role_results = [None] * len(team)
        self.unmatched_since = None
        self.battle_health = {}
        self.opening_behind_since = None
        self.opening_behind_reported = set()
        self.benchmark_started = None
        self.seat_counts = [{"decisions": 0, "moves": 0, "picks": 0} for _ in team]

    def error(self, kind, detail, seat=None):
        event = {"kind": kind, "seat": seat, "battle": self.battle, "detail": detail}
        self.problems.append(event)
        with (self.case / "errors.jsonl").open("a", encoding="utf8") as out:
            out.write(json.dumps(event, ensure_ascii=False) + "\n")

    def receive(self, event):
        kind, seat, detail = event["kind"], event["seat"], event["detail"]
        if (
            kind == "route-departure"
            and self.stress
            and self.stress["stage"] in ("ending", "undoing", "resuming")
        ):
            self.stress["departureObserved"] = True
        elif kind in ERRORS:
            self.error(kind, detail, seat)
        if kind == "early_end_departure" and seat == 0 and self.stress:
            self.stress["earlyEndId"] = detail["detail"]["actionId"]
        if kind == "route-departure" and self.args.mode == "early-end-last" and self.stress:
            frame = detail["detail"]
            if frame.get("EarlyEndDeparture") and frame["frameRound"] == self.stress["round"]:
                expected = self.stress.get("earlyEndId")
                if any(item["ActionId"] == expected for item in frame.get("battleDeviations") or []):
                    viewers = self.stress.setdefault("notifiedBeforeDraw", [])
                    if seat not in viewers:
                        viewers.append(seat)
        if kind == "run-start":
            self.role_results[seat] = detail
        if kind == "action":
            action = detail["detail"]
            identity = (event["battle"], action["actionId"])
            observed = action["actual"]
            self.observed_by.setdefault(identity, set()).add(seat)
            # The same card and target can hide a missed discard or nested choice.
            # Preserve the order and boundaries of all confirmed menus.
            picks = action.get("picks", [])
            by_seat = self.action_picks.setdefault(identity, {})
            by_seat[seat] = picks
            if len(by_seat) == len(self.team) and any(value != picks for value in by_seat.values()):
                self.error("action-pick-desync", {"action": identity, "picksBySeat": by_seat})
            injected = (event["battle"], action["actionRound"], observed["seat"] - 1) in self.injections
            if action.get("rejected") or (
                action.get("followed") is False and not (injected and observed["Kind"] == "end")
            ):
                self.error("unexpected-action", action, seat)
            if self.observed.setdefault(identity, observed) != observed:
                self.error(
                    "desync",
                    {"action": identity, "expected": self.observed[identity], "actual": observed},
                    seat,
                )
        if kind == "decision":
            name = detail["kind"]
            self.decisions[seat][name] = self.decisions[seat].get(name, 0) + 1
        if kind == "decision" and self.last_decisions[seat] != detail:
            self.changed = time.monotonic()
            self.last_decisions[seat] = detail
        if kind=="sample-menu":
            with (self.case / f"local-menus-{seat+1}.jsonl").open("a",encoding="utf8") as log:
                print(json.dumps(event),file=log)
        if kind in ("decision", "issued", "pick"):
            key = {"decision": "decisions", "issued": "moves", "pick": "picks"}[kind]
            self.seat_counts[seat][key] += 1
        if kind == "hud-visible":
            self.hud_seen.add((event["battle"], seat))
        if kind == "battle-end":
            if (event["battle"], seat) not in self.hud_seen:
                self.error("missing-hud", {"battle": event["battle"]}, seat)
            hp = self.battle_health.setdefault(event["battle"], detail["hp"])
            if detail["hp"] != hp:
                self.error("desync", {"expected": hp, "actual": detail["hp"]}, seat)
        if kind in (
            "boot",
            "listening",
            "ready",
            "room",
            "run-start",
            "battle-start",
            "battle-end",
            "issued",
            "pick",
            "action",
            "terminal",
        ):
            self.changed = time.monotonic()
        if kind == "battle-start":
            self.states[seat] = None
            if seat == 0:
                self.battle = event["battle"]
                self.last_board = None
                self.pending = 0
                self.battles.append(
                    dict(
                        detail,
                        number=self.battle,
                        target=self.random.randint(self.args.min_search, self.args.max_search),
                    )
                )
                save = (
                    self.work
                    / "0/roaming/CoopSolverSoloBatch/default/1/modded/profile1/saves/current_run_mp.save"
                )
                if save.exists():
                    shutil.copy2(save, self.work / f"battle-{self.battle}.save")
        if kind == "live_reconcile" and seat == 0:
            report = detail["detail"]
            if report.get("inputs") and report.get("matchedInputs") is False:
                injected = any(
                    (event["battle"], report.get("previousRound"), a["seat"] - 1) in self.injections
                    and a["Kind"] == "end"
                    for a in report["inputs"]
                )
                if injected:
                    if self.stress:
                        self.stress["replanObserved"] = True
                elif report.get("diverged") or not report.get("followedShownGuide"):
                    self.error("unmatched-action", report, seat)
        if seat == 0 and self.battles and event["battle"] == self.battle:
            checkpoint = self.battles[-1]
            if kind == "state" and "managedMiB" in detail:
                checkpoint.setdefault("startManagedMiB", detail["managedMiB"])
                if detail["managedMiB"] > checkpoint.get("peakManagedMiB", 0):
                    checkpoint["peakManagedMiB"] = detail["managedMiB"]
                    checkpoint["workAtPeak"] = detail.get("work")
                checkpoint["peakCommittedMiB"] = max(checkpoint.get("peakCommittedMiB", 0), detail["committedMiB"])
            elif kind == "search_packed_pass_peak":
                checkpoint["peakPackedBytes"] = max(checkpoint.get("peakPackedBytes", 0), detail["peak"])
        if kind == "state":
            if seat == 0:
                battle = event["battle"]
                if detail.get("openingOutcome") == "\u8d25" and detail.get("liveOutcome") == "\u80dc":
                    now = time.monotonic()
                    if not self.opening_behind_since or self.opening_behind_since[0] != battle:
                        self.opening_behind_since = (battle, now)
                    elapsed = now - self.opening_behind_since[1]
                    if elapsed >= 3 and battle not in self.opening_behind_reported:
                        self.opening_behind_reported.add(battle)
                        self.error("opening-loss-live-win", {"round": detail.get("round"), "seconds": elapsed}, seat)
                else:
                    self.opening_behind_since = None
            reason = detail.get("graphError")
            key = (event["battle"], detail.get("round"), reason)
            if reason and key not in self.graph_errors:
                self.graph_errors.add(key)
                self.error("graph-error", {"round": detail["round"], "error": reason}, seat)
            previous = self.states[seat]
            if (
                previous
                and self.battles
                and "work" not in self.battles[-1]
                and detail.get("work", 0) > previous["detail"].get("work", 0)
            ):
                self.changed = time.monotonic()
            self.states[seat] = event
        if kind == "issued":
            self.issued.add((seat, detail["sequence"]))
            op = detail["operation"]
            if op == "while-choosing":
                self.battles[-1]["whileChoosing"] = True
            if op == "verified-order":
                self.battles[-1]["verifiedOrderSteps"] = self.battles[-1].get("verifiedOrderSteps", 0) + 1
            if op == "early-end":
                self.stress = {
                    "seat": seat,
                    "round": detail["round"],
                    "battle": self.battle,
                    "stage": "ending",
                }
            elif op == "undo" and self.stress:
                self.stress["stage"] = "undoing"
            elif op != "early-end-last" and self.stress and self.stress["stage"] == "resuming":
                self.stress["stage"] = "recovered"
            self.battles[-1]["issued"] = self.battles[-1].get("issued", 0) + 1
        if kind == "battle-end":
            self.finished[seat] = event["battle"]
            self.states[seat] = None
        if kind == "terminal":
            self.outcomes[seat] = detail["outcome"]
        if kind in ("run-start", "battle-start", "battle-end", "terminal", "harness-error") and (
            seat == 0 or kind == "harness-error"
        ):
            print(kind, event["battle"], str(detail)[:600], flush=True)

    def publish(self, board, moves, operation="play", recorded_picks=None):
        self.sequence += 1
        prompts = [
            p
            for p in self.states[0]["detail"].get("prompts", [])
            if p["instruction"] in moves.values()
            and operation in ("play", "verified-order", "while-choosing")
        ]
        command = {
            "seq": self.sequence,
            "battle": self.battle,
            "board": board,
            "moves": moves,
            "operation": operation,
            "prompts": prompts,
            "heapGuard": bool(self.battles and self.battles[-1].get("heapGuardMiB")),
        }
        if recorded_picks is not None:
            command["recordedPicks"] = recorded_picks
        self.expected = set(moves)
        if operation in ("early-end", "early-end-last"):
            for member in moves:
                self.injections.add((self.battle, self.states[member]["detail"]["round"], member))
        if len(moves) > 1:
            self.battles[-1]["parallelRequests"] = self.battles[-1].get("parallelRequests", 0) + 1
        tmp = self.work / "next.json"
        solo.write_json(tmp, command)
        until = time.monotonic() + 2.0
        while True:
            try:
                tmp.replace(self.work / "command.json")
                break
            except PermissionError:
                if time.monotonic() >= until:
                    raise
                time.sleep(0.005)
        self.pending = self.sequence if moves else 0
        self.deadline = time.monotonic() + 1.5

    def coordinate(self):
        if not self.battle or any(
            not e or e["battle"] != self.battle or "round" not in e["detail"] for e in self.states
        ):
            return
        states = [e["detail"] for e in self.states]
        host = states[0]
        battle = self.battles[-1]
        now = time.monotonic()
        if self.args.benchmark_seconds:
            if self.args.benchmark_idle:
                # A mandatory start-of-combat menu blocks the action queue.
                # Measure idle frames at the same menu as the active search.
                ready = all(state["idle"] and state["phase"] == "Play" for state in states) or (
                    any(state.get("menu") for state in states) and all(state["work"] == 0 for state in states)
                )
            else:
                ready = host["work"] > 0
            if self.benchmark_started is None and ready:
                self.benchmark_started = now
            return
        opening_menu = any(state["openingChoice"] and state["menu"] for state in states)
        if "work" not in battle:
            regular = host["work"] >= battle["target"] or host["exhausted"] or host["memory"]
            if regular or soak_heap_pressure(host):
                if not regular:
                    battle["heapGuardMiB"] = host["managedMiB"]
                    print("heap-guard", self.battle, host["managedMiB"], host["work"], battle["target"], flush=True)
                battle.update(work=host["work"], exhausted=host["exhausted"], memory=host["memory"])
                self.publish(None, {})
                self.changed = now
                print("playback", self.battle, battle["work"], flush=True)
            elif opening_menu:
                if not battle.get("openingMenuEnabled"):
                    # An opening selection can finish its own search before the
                    # full combat reaches the configured budget.
                    self.publish(None, {})
                    battle["openingMenuEnabled"] = True
                if self.args.mode != "choice":
                    return
            else:
                return
        boards = {s["board"] for s in states}
        if None in boards or len(boards) != 1:
            if None in boards:
                self.unmatched_since = None
            elif self.unmatched_since is None:
                self.unmatched_since = now
            elif now - self.unmatched_since > 8:
                self.error("desync", {"reason": "settled boards differ", "states": states})
                self.unmatched_since = now
            return
        self.unmatched_since = None
        board = host["board"]
        if self.pending:
            acknowledged = {seat for seat in self.expected if (seat, self.pending) in self.issued}
            if acknowledged and board == self.last_board:
                return
            if acknowledged != self.expected and now < self.deadline:
                return
            if len(acknowledged) > 1:
                battle["parallelGroups"] = battle.get("parallelGroups", 0) + 1
            self.pending = 0

        choices = {i: s["move"] for i, s in enumerate(states) if s["move"]}
        if self.stress and self.stress["stage"] in ("ending", "undoing"):
            seat = self.stress["seat"]
            if self.args.mode == "undo":
                if states[seat]["ready"]:
                    self.last_board = board
                    self.publish(board, {seat: "undo"}, "undo")
                    return
                if self.stress["stage"] == "ending":
                    return
            self.stress["stage"] = "resuming"
        # In serial runs a guest may still display the previous graph after
        # the host has started checking its suffix. Keep the stress modes free
        # to exercise that interleaving, but wait for publication in serial.
        if self.args.mode == "serial" and any(s["hold"] != "None" for s in states):
            return
        if not choices:
            first = host.get("first")
            # A newly verified suffix can precede the party HUD update. The
            # fallback must never play it against the previous displayed line.
            if first and now - self.changed > 1.5 and all(s["hold"] == "None" for s in states):
                seat = 0 if first["Owner"] == 1 else first["Owner"] - 999
                if 0 <= seat < len(states) and states[seat]["canAct"] and not any(s["menu"] for s in states):
                    self.last_board = board
                    self.publish(board, {seat: first}, "verified-order")
            return
        self.last_board = board
        if self.args.mode in ("undo", "deviate", "early-end-last") and self.stress is None:
            candidates = [i for i, move in choices.items() if states[i]["moveKind"] == "Card"]
            active = sum(s["alive"] and not s["ready"] for s in states)
            if self.args.mode == "early-end-last":
                if any(s["hold"] != "None" for s in states):
                    return
                inject = active == 1 and sum(s["alive"] for s in states) >= 2
            else:
                inject = active >= 2
            if candidates and inject:
                player = self.random.choice(candidates)
                op = "early-end-last" if self.args.mode == "early-end-last" else "early-end"
                self.publish(board, {player: choices[player]}, op)
                if op == "early-end-last":
                    self.stress = {"seat": player, "round": states[player]["round"],
                                   "battle": self.battle, "stage": "ending"}
                return
        choice_moves = [p["instruction"] for p in host["prompts"]]
        if self.args.mode != "parallel" or any(move in choice_moves for move in choices.values()):
            seat = min(
                choices, key=lambda i: states[i]["step"] if states[i]["step"] is not None else 1_000_000
            )
            if self.args.mode == "delay":
                seat = self.random.choice(list(choices))
                time.sleep(self.random.uniform(0.07, 0.45))
            choices = {seat: choices[seat]}
        if any(s["menu"] for s in states):
            if self.args.mode != "choice" or battle.get("whileChoosing"):
                return
            self.publish(board, choices, "while-choosing")
        else:
            self.publish(board, choices)

    def validate_actions(self):
        expected = set(range(len(self.team)))
        for identity, viewers in self.observed_by.items():
            if viewers != expected:
                self.error("incomplete-action", {"action": identity, "missing": sorted(expected - viewers)})
        for checkpoint in self.battles:
            number = checkpoint["number"]
            observed = sum(battle == number for battle, _ in self.observed)
            checkpoint["confirmedActions"] = observed
            if observed != checkpoint.get("issued", 0):
                self.error(
                    "unconfirmed-input",
                    {"battle": number, "confirmed": observed, "issued": checkpoint.get("issued", 0)},
                )
            if "work" not in checkpoint:
                self.error("no-playback", {"battle": number})

    def monitor(self, clients):
        self.changed = time.monotonic()
        offsets = [0] * len(clients)
        next_sample = 0
        while True:
            if self.battles and time.monotonic() >= next_sample:
                next_sample = time.monotonic() + 2
                measure_clients(clients, self.states, self.battles[-1], self.battle)
            for i, (client, server, path) in enumerate(clients):
                for offset, event in events(path, offsets[i]):
                    offsets[i] = offset
                    self.receive(event)
                if not self.outcomes[i] and (
                    client.poll() is not None or (server is not None and server.poll() is not None)
                ):
                    self.error(
                        "client-exit",
                        {"client": client.poll(), "server": server.poll() if server is not None else None},
                        i,
                    )
                    return "client-exit"
            if any(e["kind"] == "harness-error" for e in self.problems):
                return "harness-error"
            if all(self.outcomes):
                if len(set(self.outcomes)) != 1:
                    self.error("desync", self.outcomes)
                    return "desync"
                return self.outcomes[0]
            if self.args.max_battles and min(self.finished) >= self.args.max_battles:
                return "battle-limit"
            if self.benchmark_started is not None:
                if time.monotonic() - self.benchmark_started >= self.args.benchmark_seconds:
                    self.battles[-1]["work"] = self.states[0]["detail"]["work"]
                    return "benchmark"
            if time.monotonic() - self.changed > self.args.stall_seconds:
                self.error("stalled", self.states)
                return "stalled"
            if time.monotonic() - self.started > self.args.run_seconds:
                self.error("timeout", self.states)
                return "timeout"
            self.coordinate()
            time.sleep(0.04)


def play(args, batch, probe, team, seed, number):
    args.ai_seats = 0 if args.combat_only else len(team)
    if args.ai_seats>=3 and os.getenv("COOP_SOAK_RESERVE")=="1":
        memory=(ctypes.c_ulonglong*8)()
        memory[0]=64
        if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory)): raise ctypes.WinError()
        # Three local models plus the games reached the commit reserve in Blitz.
        # Long three-seat runs grew past the reserve in act 3 with three
        # resident models. Leave room for the later combat states as well.
        reserve=4300 if len(team)==3 else 3500
        args.ai_seats=max(0,min(len(team),(memory[4]//1048576-len(team)*1480-reserve)//550))
        os.environ["DOTNET_GCConserveMemory"]="7"
    case = batch / f"{number:03d}-{'-'.join(team).lower()}"
    case.mkdir()
    solo.write_json(
        case / "inputs.json",
        {
            "team": team,
            "seed": seed,
            "gameMode": args.game_mode, "temperature": args.temperature, "ascension": args.ascension,
            "mode": args.mode,
            "budget": [args.min_search, args.max_search],
            "weights": [args.weights[role].name for role in team[:args.ai_seats]],
            "resume": str(args.resume) if args.resume else None,
            "cores": args.cores,
            "memory": args.memory,
            "benchmarkSeconds": args.benchmark_seconds,
            "benchmarkIdle": args.benchmark_idle,
            "renderHost": args.render_host,
        },
    )
    parent = batch
    while len(str(parent)) > 100:
        parent = parent.parent
    with solo.isolated_game_directory(parent, prefix="mp-") as scratch:
        work = Path(scratch)
        solo.within(parent, work)
        control = Coordinator(args, case, work, team, seed)
        processes = solo.RunProcesses()
        outcome = "harness-error"
        with contextlib.ExitStack() as logs:
            try:
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as listener:
                    listener.bind(("127.0.0.1", 0))
                    port = listener.getsockname()[1]
                clients = [
                    create_seat(args, case, work, i, team, seed, port, probe, processes, logs)
                    for i in range(len(team))
                ]
                outcome = control.monitor(clients)
                if outcome in ("victory", "defeat", "battle-limit"):
                    control.validate_actions()
            except (
                OSError,
                RuntimeError,
                ValueError,
                KeyError,
                subprocess.SubprocessError,
                zipfile.BadZipFile,
            ) as exc:
                control.error("harness-error", str(exc))
            finally:
                processes.close()
        for i in range(len(team)):
            game_log = work / str(i) / "game.log"
            if game_log.exists():
                for line in game_log.read_text(encoding="utf8", errors="replace").splitlines():
                    if solo.NATIVE_ERRORS.search(line) and not solo.ADVISOR_VOCAB_MANIFEST_NOISE.search(line):
                        control.error("native-error", line[:750], i)
        if args.mode in ("undo", "deviate", "early-end-last") and (
            not control.stress or control.stress["stage"] != "recovered"
        ):
            control.error("stress-incomplete", control.stress)
        if args.mode == "early-end-last" and (
            not control.stress or sorted(control.stress.get("notifiedBeforeDraw", [])) != list(range(len(team)))
        ):
            control.error("early-end-notification-missing", control.stress)
        if args.mode == "choice" and not any(b.get("whileChoosing") for b in control.battles):
            control.error("stress-incomplete", "No validated action while another seat was choosing")
        if not all(control.role_results) and not control.problems:
            control.error("missing-seat", control.role_results)
        for i, role in enumerate(team):
            trace_path = case / f"advisor-{i + 1}.jsonl"
            samples = []
            if trace_path.exists():
                samples = [json.loads(line) for line in trace_path.read_text(encoding="utf8").splitlines()]
                if any(sample.get("character") != role for sample in samples):
                    control.error("wrong-advisor", role, i)
            if i < args.ai_seats and not args.resume and not samples:
                control.error("missing-advisor", role, i)
            control.seat_counts[i].update(
                samples=len(samples),
                nonFirst=sum(sample["first"] != sample["selected"] for sample in samples),
                multiplayerOffers=sum("specialRows" in sample for sample in samples),
                multiplayerPicks=sum(
                    sample["selected"] in sample.get("specialRows", []) for sample in samples
                ),
            )
        if args.keep_trace or control.problems:
            with zipfile.ZipFile(case / "actions.zip", "w", zipfile.ZIP_DEFLATED) as trace:
                for f in work.glob("*/events.jsonl"):
                    trace.write(f, f"seat-{int(f.parent.name) + 1}.jsonl")
                if args.keep_trace:
                    for f in work.rglob("coop-solver-route.jsonl"):
                        trace.write(f, f"route-{f.relative_to(work).parts[0]}.jsonl")
        if control.problems:
            latest = (
                work / "0/roaming/CoopSolverSoloBatch/default/1/modded/profile1/saves/current_run_mp.save"
            )
            if latest.is_file():
                shutil.copy2(latest, case / "current_run_mp.save")
            with zipfile.ZipFile(case / "evidence.zip", "w", zipfile.ZIP_DEFLATED) as bundle:
                affected = {e["battle"] for e in control.problems}
                for path in [
                    *work.glob("*/game.log"),
                    *work.glob("*/server.log"),
                    *work.glob("*/native-stderr.log"),
                    *work.glob("battle-*.save"),
                ]:
                    if path.suffix == ".save":
                        if int(path.stem.split("-")[1]) in affected:
                            bundle.write(path, path.name)
                    else:
                        with path.open("rb") as log:
                            limit = 160_000 if path.name == "native-stderr.log" else 2_000_000
                            log.seek(max(0, path.stat().st_size - limit))
                            bundle.writestr(str(path.relative_to(work)), log.read())
        summary = {
            "team": team,
            "seed": seed,
            "gameMode": args.game_mode, "temperature": args.temperature, "ascension": args.ascension,
            "mode": args.mode,
            "outcome": outcome,
            "aiSeats": args.ai_seats,
            "stress": control.stress,
            "errors": len(control.problems),
            "battles": len(control.battles),
            "heapGuardStarts": sum("heapGuardMiB" in b for b in control.battles),
            "seats": control.seat_counts,
            "visibleHudCount": len(control.hud_seen),
        }
        if control.problems:
            with (batch / "errors.jsonl").open("a", encoding="utf8") as stream:
                for issue in control.problems:
                    stream.write(
                        json.dumps(dict(case=case.name, seed=seed, **issue), ensure_ascii=False) + "\n"
                    )
        solo.write_json(
            case / "result.json",
            dict(
                summary,
                checkpoints=control.battles,
                decisions=control.decisions,
                clients=control.role_results,
            ),
        )
        print(summary, flush=True)
        return summary


def regression_evidence(output):
    """Summarize the actual prompt/route transitions, even on a losing run."""
    runs = sorted(output.glob("20*/summary.json"))
    if not runs:
        return {}
    summary = json.loads(runs[-1].read_bytes())[0]
    report = {"run": runs[-1].parent.name, "errors": summary.get("errors"),
              "outcome": summary.get("outcome"), "stress": summary.get("stress"), "views": []}
    for path in runs[-1].parent.glob("*/actions.zip"):
        with zipfile.ZipFile(path) as archive:
            for name in sorted(n for n in archive.namelist() if n.startswith("seat-")):
                view = {"seat": name, "tyranny": [], "seance": [], "outcomes": [], "graphErrors": []}
                with archive.open(name) as stream:
                    for raw in stream:
                        e = json.loads(raw)
                        d = e.get("detail") or {}
                        if e["kind"] == "pick" and d.get("source") == "TYRANNY_POWER":
                            view["tyranny"].append(d)
                        elif e["kind"] == "action":
                            action = d.get("detail") or {}
                            if (action.get("actual") or {}).get("cardOrPotion") == "SEANCE":
                                view["seance"].append([d.get("round"), action.get("picks"), action.get("followed")])
                        elif e["kind"] == "state":
                            state = [d.get("round"), d.get("openingOutcome"), d.get("liveOutcome")]
                            if view["outcomes"][-1:] != [state]:
                                view["outcomes"].append(state)
                            if d.get("graphError") and d["graphError"] not in view["graphErrors"]:
                                view["graphErrors"].append(d["graphError"])
                report["views"].append(view)
    return report


def replay_saved_battles(args):
    """Run a bounded, explicit local regression queue between isolated games."""
    if args.resume or os.environ.get("COOP_SOAK_RESERVE") != "1":
        return
    root = args.output.resolve().parent
    folder = root / "regression"
    manifest = folder / "queue.json"
    if not manifest.is_file() or not args.output.name.startswith("case-"):
        return
    import soak
    for item in json.loads(manifest.read_bytes()):
        label = item["name"]
        if not label.replace("-", "").isalnum():
            raise ValueError("Invalid replay name")
        output = folder / label
        done = output / "done.json"
        if done.exists() and json.loads(done.read_bytes()).get("sha256") == item["sha256"]:
            continue
        if (root / "STOP").exists():
            return
        save = folder / (label + ".save")
        seats = len(json.loads(save.read_bytes())["players"])
        commit, ram = soak.free()
        needed = max(item.get('commitMiB', 0), 1200 + 1250 * seats if seats > 1 else soak.required_commit(1))
        if commit < needed:
            print("regression deferred", label, commit, "MiB available,", needed, "MiB needed", flush=True)
            continue
        game = Path(item["game"])
        package = folder / (label + ".zip" if item.get("instrumented") else "candidate.zip")
        if hashlib.sha256(package.read_bytes()).hexdigest() != item["sha256"]:
            raise ValueError("Regression build changed")
        cmd = ["--game", str(game), "--package", str(package), "--resume", str(save),
               "--combat-only", "--keep-trace", "--output", str(output),
               "--cores", "2", "--memory", str(item.get("memoryMb", 100 if seats >= 2 else 250)),
               "--min-search", str(item["budget"]), "--max-search", str(item["budget"]),
               "--stall-seconds", "90", "--run-seconds", "600"]
        if args.ritsu:
            cmd.extend(["--ritsu", str(args.ritsu)])
        print("regression", label, flush=True)
        if seats == 1:
            # Keep menu sampling and the solo probe's environment local to its process.
            import sys
            role = json.loads(save.read_bytes())["players"][0]["character_id"].split(".")[-1]
            cmd.remove("--keep-trace")
            idx = cmd.index("--stall-seconds")
            del cmd[idx:idx+2]
            cmd.extend(["--characters", role, "--local-menus", "--max-battles", "1"])
            env = dict(os.environ, COOP_BATCH_TREE_SAMPLES="1" if item.get("treeSamples") else "0")
            code = subprocess.run([sys.executable, "-B", "-u", str(Path(__file__).with_name("solo-batch.py")), *cmd], env=env).returncode
        else:
            if item.get("renderSeconds"):
                cmd.extend(["--render-host", "--benchmark-seconds", str(item["renderSeconds"])])
                if item.get("idle"):
                    cmd.append("--benchmark-idle")
            code = main([*cmd, "--mode", item.get("mode", "serial")])
        if seats > 1:
            solo.write_json(output / "observed.json", regression_evidence(output))
        solo.write_json(output / "done.json", {"code": code, "sha256": item["sha256"]})
        if (root / "STOP").exists():
            return


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, required=True)
    parser.add_argument("--package", type=Path, required=True)
    parser.add_argument("--ritsu", type=Path, help="Use this external RitsuLib even in combat-only mode")
    parser.add_argument("--output", type=Path, default=ROOT / "work/multi-batch")
    parser.add_argument("--characters", nargs="+", choices=solo.ROLES, default=["DEFECT", "NECROBINDER"])
    parser.add_argument(
        "--combat-only", action="store_true", help="Use a saved combat without loading SpireAdvisor"
    )
    parser.add_argument(
        "--keep-trace", action="store_true", help="Keep a compressed action trace even for a passing run"
    )
    parser.add_argument(
        "--resume", type=Path, help="Replay an isolated MP checkpoint with its own seats, seed and ascension"
    )
    pairs = parser.add_mutually_exclusive_group()
    pairs.add_argument(
        "--pairs", action="store_true", help="All 21 unordered pairs including duplicate roles"
    )
    pairs.add_argument("--ordered-pairs", action="store_true", help="All 36 host and guest combinations")
    parser.add_argument("--runs", type=int, default=1)
    parser.add_argument("--seed", default="MPTEST")
    parser.add_argument(
        "--mode", choices=["serial", "parallel", "delay", "undo", "deviate", "early-end-last", "choice"], default="serial"
    )
    parser.add_argument(
        "--ascension", type=int, choices=range(11), help="Default A10, with every seventh run at A0–A9"
    )
    parser.add_argument("--min-search", type=int, default=1_000_000)
    parser.add_argument("--max-search", type=int, default=3_000_000)
    parser.add_argument("--memory", type=int, default=1000)
    parser.add_argument("--cores", type=int, default=4)
    parser.add_argument("--benchmark-seconds", type=int, default=0,
                        help="Measure continuous search on the first board, with no scripted combat inputs")
    parser.add_argument("--benchmark-idle", action="store_true",
                        help="Measure the first board with search disabled")
    parser.add_argument("--render-host", action="store_true", help="Render the host window instead of running it headless")
    parser.add_argument("--max-battles", type=int, default=0)
    parser.add_argument("--stall-seconds", type=int, default=100)
    parser.add_argument("--run-seconds", type=int, default=7200)
    parser.add_argument(
        "--models", type=Path, default=Path(os.environ["LOCALAPPDATA"]) / "SpireAdvisor/models"
    )
    parser.add_argument(
        "--inference-python", type=Path, default=Path.home() / ".spireadvisor/venv/Scripts/python.exe"
    )
    parser.add_argument("--game-mode", choices=["Standard","Dread","Blitz"], default="Standard")
    parser.add_argument("--temperature", type=float, choices=[1,2,3,5], default=1)
    parser.add_argument("--local-menus", action="store_true", help="Sample visible choices without SpireAdvisor")
    args = parser.parse_args(argv)
    replay_saved_battles(args)
    if args.local_menus:
        if args.resume or args.game_mode != "Standard": parser.error("Local menus need a new standard run")
        args.combat_only = True
        os.environ["COOP_BATCH_LOCAL_MENUS"]="1"
    if args.resume:
        args.game_mode = json.loads(args.resume.read_bytes()).get("game_mode", "standard").title()
    if args.game_mode == "Dread":
        args.ascension = 10
    if args.game_mode == "Blitz":
        if args.ascension is None: args.ascension = 5
        if not 0 <= args.ascension <= 5: parser.error("Blitz supports A0 to A5")
    os.environ.update(COOP_BATCH_GAME_MODE=args.game_mode, COOP_BATCH_TEMPERATURE=str(args.temperature))
    if args.benchmark_seconds and (not args.combat_only or args.mode != "serial"):
        parser.error("Performance sampling requires --combat-only and serial mode")
    if args.benchmark_idle and args.benchmark_seconds <= 0:
        parser.error("--benchmark-idle requires --benchmark-seconds")
    if args.combat_only and not args.local_menus:
        if not args.resume:
            parser.error("--combat-only requires --resume")
        args.max_battles = 1
    if args.resume:
        if args.pairs or args.ordered_pairs or args.runs != 1:
            parser.error("A checkpoint describes exactly one run")
        args.resume = args.resume.resolve(strict=True)
        checkpoint = json.loads(args.resume.read_bytes())
        players = sorted(checkpoint["players"], key=lambda p: p["net_id"])
        args.characters = [p["character_id"].split(".")[-1] for p in players]
        ids = [p["net_id"] for p in players]
        if ids != [1] + list(range(1000, 999 + len(ids))):
            parser.error("Expected a checkpoint produced by the local multiplayer runner")
        args.seed = checkpoint["rng"]["seed"]
        args.ascension = checkpoint["ascension"]
    if not 2 <= len(args.characters) <= 4 or not 1 <= args.min_search <= args.max_search or args.runs < 1:
        parser.error("Use 2–4 seats and positive budgets.")
    if (
        args.cores < 1
        or args.memory < 100
        or args.max_battles < 0
        or min(args.run_seconds, args.stall_seconds) <= 0
    ):
        parser.error("Use a positive CPU count and timeout, at least 100 MB and a nonnegative battle limit")
    args.game = args.game.resolve(strict=True)
    args.package = args.package.resolve(strict=True)
    try:
        release = solo.check_package(args.game, args.package)
    except (ValueError, zipfile.BadZipFile) as exc:
        parser.error(str(exc))
    if args.ritsu:
        args.ritsu = args.ritsu.resolve(strict=True)
    elif not args.combat_only:
        args.ritsu = solo.installed_framework(args.game)
    args.multiplayer = True
    args.sample_advisor = True
    teams = list(itertools.combinations_with_replacement(solo.ROLES, 2)) if args.pairs else [args.characters]
    if args.ordered_pairs:
        teams = list(itertools.product(solo.ROLES, repeat=2))
    args.weights = {}
    if not args.combat_only:
        for role in set(itertools.chain.from_iterable(teams)):
            args.weights[role] = solo.model_for(args.models, role, args.game_mode)
            if not args.weights[role]:
                parser.error(f"No local model for {role} in {args.models}")
    batch = args.output.resolve() / dt.datetime.now().strftime("%Y%m%d-%H%M%S-%f")
    batch.mkdir(parents=True)
    print(batch, flush=True)
    probe = solo.compile_probe(args, batch, ROOT / "tests/MultiBatch/ResearchProbe.cs")
    solo.write_json(
        batch / "build.json",
        {
            "package": str(args.package),
            "sha256": hashlib.sha256(args.package.read_bytes()).hexdigest(),
            "game": release,
            "framework": str(args.ritsu) if args.ritsu else "embedded",
        },
    )
    results = []
    fixed_level = args.ascension
    for i, team in enumerate(teams * args.runs, 1):
        args.ascension = fixed_level if fixed_level is not None else ((i // 7 - 1) % 10 if i % 7 == 0 else 10)
        seed = args.seed if args.resume else f"{args.seed}{i:02d}"
        try:
            result = play(args, batch, probe, team, seed, i)
        except (OSError, ValueError, RuntimeError, subprocess.SubprocessError, zipfile.BadZipFile) as exc:
            result = {
                "team": team,
                "seed": seed,
                "gameMode": args.game_mode, "temperature": args.temperature, "ascension": args.ascension,
                "outcome": "harness-error",
                "errors": 1,
                "battles": 0,
            }
            with (batch / "errors.jsonl").open("a", encoding="utf8") as stream:
                stream.write(json.dumps(dict(**result, error=str(exc)), ensure_ascii=False) + "\n")
        results.append(result)
        solo.write_json(batch / "summary.json", results)
    return int(any(r["errors"] for r in results))


if __name__ == "__main__":
    raise SystemExit(main())
