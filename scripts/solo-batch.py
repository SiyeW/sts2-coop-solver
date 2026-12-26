"""Run the real Windows game with isolated run data and a local SpireAdvisor server."""

from __future__ import annotations

import argparse
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import zipfile


ROOT = Path(__file__).resolve().parents[1]
ROLES = ("IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL")
ERRORS = {
    "snapshot-target-changed", "live_loss_increase", "live_suffix_difference",
    "hud-search-error", "capture_rejected", "choice_departure", "packed_replay_error", "search_error", "auto_play_position_mismatch", "auto_play_choice_departure",
    "opening_promotion_failed", "playback-route-departure", "playback-stopped", "playback-stalled",
    "playback-unavailable", "search-stalled", "ai-stalled", "harness-error",
}
NATIVE_ERRORS = re.compile(
    r"System\.OutOfMemoryException|declared min game version .* higher|\[CoopSolver\] Startup failed|Unhandled exception|\[ERROR\].*(?:exception|failed to (?:load|initialize|execute)|exception starting)",
    re.IGNORECASE,
)
ADVISOR_VOCAB_MANIFEST_NOISE = re.compile(
    r"trying to deserialize mod manifest json at path .*[/\\]SpireAdvisor[/\\]vocab[/\\]"
    r"(?:v01131[/\\])?removal-ratings\.json:",
    re.IGNORECASE,
)
RETAIN_LOG_BYTES = 1_000_000


def write_json(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def stage_file(source: Path, dest: Path):
    dest.parent.mkdir(parents=True, exist_ok=True)
    if source.name in ("SlayTheSpire2.pck", "SlayTheSpire2.exe"):
        try:
            dest.symlink_to(source)
        except OSError:
            os.link(source, dest)
    else:
        try:
            os.link(source, dest)
        except OSError:
            shutil.copy2(source, dest)


def within(parent: Path, child: Path):
    if not child.resolve().is_relative_to(parent.resolve()):
        raise ValueError(f"Temporary path escaped the batch directory: {child}")


class JobLimits(ctypes.Structure):
    _fields_ = [
        ("per_process_time", ctypes.c_int64), ("per_job_time", ctypes.c_int64),
        ("flags", wintypes.DWORD), ("working_set_min", ctypes.c_size_t),
        ("working_set_max", ctypes.c_size_t), ("active_process_limit", wintypes.DWORD),
        ("affinity", ctypes.c_size_t), ("priority", wintypes.DWORD),
        ("scheduling", wintypes.DWORD), ("io", ctypes.c_uint64 * 6),
        ("process_memory", ctypes.c_size_t), ("job_memory", ctypes.c_size_t),
        ("peak_process_memory", ctypes.c_size_t), ("peak_job_memory", ctypes.c_size_t),
    ]


class RunProcesses:
    def __init__(self):
        self.api = ctypes.WinDLL("kernel32", use_last_error=True)
        self.api.CreateJobObjectW.argtypes = (ctypes.c_void_p, wintypes.LPCWSTR)
        self.api.CreateJobObjectW.restype = wintypes.HANDLE
        self.api.SetInformationJobObject.argtypes = (wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD)
        self.api.AssignProcessToJobObject.argtypes = (wintypes.HANDLE, wintypes.HANDLE)
        self.api.TerminateJobObject.argtypes = (wintypes.HANDLE, wintypes.UINT)
        self.api.QueryInformationJobObject.argtypes = (wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p,
                                                       wintypes.DWORD, ctypes.c_void_p)
        self.api.CloseHandle.argtypes = (wintypes.HANDLE,)
        self.handle = self.api.CreateJobObjectW(None, None)
        if not self.handle:
            raise ctypes.WinError(ctypes.get_last_error())
        limits = JobLimits()
        limits.flags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        # JobObjectExtendedLimitInformation
        if not self.api.SetInformationJobObject(self.handle, 9, ctypes.byref(limits), ctypes.sizeof(limits)):
            error = ctypes.WinError(ctypes.get_last_error())
            self.api.CloseHandle(self.handle)
            raise error
        self.processes = []

    def start(self, *args, **kwargs):
        process = subprocess.Popen(*args, **kwargs)
        if not self.api.AssignProcessToJobObject(self.handle, int(process._handle)):
            error = ctypes.WinError(ctypes.get_last_error())
            process.kill()
            process.wait(timeout=10)
            raise error
        self.processes.append(process)
        return process

    def close(self):
        if not self.handle:
            return
        # The game also creates a separate search process. Its mapped DLLs
        # must be released before TemporaryDirectory removes the isolated game.
        handle, self.handle = self.handle, None
        try:
            if not self.api.TerminateJobObject(handle, 1):
                raise ctypes.WinError(ctypes.get_last_error())
            # With several headless seats Windows can report zero active job
            # members before all process handles signal. Bound the combined
            # wait once for the entire job, and still fail on a stuck child.
            deadline = time.monotonic() + 60
            # JOBOBJECT_BASIC_ACCOUNTING_INFORMATION: four LARGE_INTEGER
            # counters, page faults, total processes, active processes, exited.
            info = (wintypes.DWORD * 12)()
            while True:
                if not self.api.QueryInformationJobObject(handle, 1, ctypes.byref(info), ctypes.sizeof(info), None):
                    raise ctypes.WinError(ctypes.get_last_error())
                if info[10] == 0:
                    break
                if time.monotonic() >= deadline:
                    raise RuntimeError("Isolated game job did not release all child processes")
                time.sleep(0.04)
        finally:
            self.api.CloseHandle(handle)
        for process in self.processes:
            process.wait(timeout=max(0, deadline - time.monotonic()))


def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def install_advisor_sampler(server, multiplayer=False):
    path = server / "infer.py"
    original = path.read_text(encoding="utf-8")
    needle = "state.pending_recommended = ux_res.chosen"
    if original.count(needle) != 1:
        raise RuntimeError("Cannot attach sampling to this SpireAdvisor build")
    indent = original.split(needle)[0].rsplit("\n", 1)[-1]
    if indent.strip():
        raise RuntimeError("Unexpected recommendation assignment")
    code = ("\n" + indent).join([
        "selected = ux_res.chosen",
        "if not in_combat:",
        "    from coop_batch_sampling import prioritize",
        "    selected = prioritize(actions, frame, frame_char)",
        "state.pending_recommended = selected",
    ])
    patched = original.replace(needle, code)
    compile(patched, str(path), "exec")
    path.write_text(patched, encoding="utf-8")
    shutil.copyfile(ROOT / "tests/SoloBatch/coop_batch_sampling.py", server / "coop_batch_sampling.py")


def model_for(models, role, mode):
    options = [p for p in models.glob("*.pt") if p.name.upper().startswith(role)]
    dread = [p for p in options if "dread" in p.name.lower() or "恐惧" in p.name]
    regular = [p for p in options if p not in dread]
    return max((dread if mode == "Dread" and dread else regular), key=lambda p: p.stat().st_mtime, default=None)


def check_package(game: Path, package: Path):
    release = json.loads((game / "release_info.json").read_bytes())
    series = ".".join(release["version"].lstrip("vV").split(".")[:2])
    with zipfile.ZipFile(package) as archive:
        payload = f"CoopSolver/compat/{series}/"
        required = ["CoopSolver/CoopSolver.dll", "CoopSolver/CoopSolver.json"]
        manifest = json.loads(archive.read("CoopSolver/CoopSolver.json"))
        minimum = manifest.get("min_game_version")
        if minimum and tuple(map(int, release["version"].lstrip("vV").split("."))) < tuple(map(int, minimum.split("."))):
            raise ValueError(f"Package requires {minimum} or later, game is {release['version']}")
        if manifest.get("extra_dlls"):
            required.extend("CoopSolver/" + name for name in manifest["extra_dlls"])
            if any(item.filename.lower().endswith(".exe") for item in archive.infolist()):
                raise ValueError("The managed CoopSolver package contains a native executable")
        else:
            required.extend(payload + name for name in (
                "CoopBots.Kernel.dll", "CoopSolver.Planning.dll", "CoopSolver.Worker.dll",
                "CoopSolver.SearchHost.exe", "embedded/STS2-RitsuLib.Runtime.dll",
            ))
        missing = [name for name in required if name not in archive.namelist() or not archive.getinfo(name).file_size]
        if missing:
            raise ValueError(f"Package does not support this game ({release['version']}): missing {missing[0]}")
    return release


def installed_framework(game: Path):
    candidates = [game / "mods/STS2-RitsuLib",
                  game.parent.parent / "workshop/content/2868840/3747602295"]
    versions = {}
    for folder in candidates:
        manifest = folder / "mod_manifest.json"
        if manifest.is_file():
            data = json.loads(manifest.read_bytes())
            if data.get("id") == "STS2-RitsuLib":
                versions[folder] = tuple(int(n) for n in data["version"].split("."))
    return max(versions, key=versions.get) if versions else None


def stage_game(args, scratch, port, probe, account_id=1):
    game = scratch / "game"
    user = scratch / "roaming" / "CoopSolverSoloBatch"
    local = scratch / "local"
    temp = scratch / "temp"
    for path in (game, user, local, temp):
        path.mkdir(parents=True)
    for source in args.game.iterdir():
        if source.is_file() and source.suffix.lower() in {".exe", ".dll", ".pck", ".json"}:
            stage_file(source, game / source.name)
    for source in (args.game / "data_sts2_windows_x86_64").rglob("*"):
        if source.is_file():
            stage_file(source, game / source.relative_to(args.game))
    (game / "override.cfg").write_text(
        '[application]\nconfig/use_custom_user_dir=true\nconfig/custom_user_dir_name="CoopSolverSoloBatch"\n',
        encoding="utf-8",
    )
    mods = game / "mods"
    mods.mkdir()
    with zipfile.ZipFile(args.package) as package:
        for item in package.infolist():
            within(mods, mods / item.filename)
        package.extractall(mods)
    if native := getattr(args, "native_mod", None):
        shutil.copytree(native.parent, mods / "NativeGameplayMod")
        for i, extra in enumerate(getattr(args,"extra_native_mod",[])):
            shutil.copytree(extra.parent, mods / f"NativeGameplayMod{i + 2}")
    framework = getattr(args, "ritsu", None)
    solver_manifest = json.loads((mods / "CoopSolver/CoopSolver.json").read_bytes())
    needs_framework = any(dependency.get("id") == "STS2-RitsuLib"
                          for dependency in solver_manifest.get("dependencies", []))
    if not framework and (needs_framework or not args.combat_only):
        framework = installed_framework(args.game)
    if framework or needs_framework or not args.combat_only:
        shutil.copytree(framework or args.game / "mods/STS2-RitsuLib", mods / "STS2-RitsuLib")
    # Optional compatibility test. BaseLib inspects properties before the main menu.
    if baselib := getattr(args, "baselib", None):
        shutil.copytree(baselib, mods / "BaseLib")
    if not args.combat_only:
        shutil.copytree(args.game / "mods/SpireAdvisor", mods / "SpireAdvisor")
        if args.sample_advisor:
            install_advisor_sampler(mods / "SpireAdvisor" / "server", getattr(args, "multiplayer", False))
    artifact = mods / "ResearchProbe"
    artifact.mkdir()
    shutil.copy2(probe, artifact / "ResearchProbe.dll")
    write_json(artifact / "ResearchProbe.json", {
        "id": "ResearchProbe", "name": "CoopSolver solo batch", "author": "CoopSolver",
        "description": "Isolated single-player regression driver", "version": "1.0.0",
        "has_dll": True, "has_pck": False, "dependencies": [], "affects_gameplay": False,
        "min_game_version": json.loads((game / "release_info.json").read_bytes())["version"].lstrip("v"),
    })
    config_path = mods / "SpireAdvisor" / "SpireAdvisor.config.json"
    if not args.combat_only:
        bind = subprocess.run([shutil.which("pwsh") or "powershell", "-NoProfile", "-File",
                        str(ROOT / "scripts/prepare-batch-advisor.ps1"), "-Sandbox", str(scratch.resolve())],
                       capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)
        if bind.returncode:
            raise RuntimeError(bind.stderr.decode("utf8", errors="replace")[-1600:])
        cfg = json.loads(config_path.read_text(encoding="utf-8-sig"))
        cfg.update(server_host="127.0.0.1", server_port=port, auto_manage_server=False,
                   models_dir=str(args.models), selected_model="auto", autoplay_enabled=True,
                   autoplay_auto_restart=False, start_visible=False, start_detailed=False,
                   highlight_enabled=False, show_topbar_winrate=False, log_decisions=False,
                   dump_frames=False, scan_interval_ms=100, autoplay_delay_map_ms=140,
                   autoplay_delay_macro_ms=140, autoplay_delay_card_select_ms=100,
                   autoplay_delay_auto_proceed_ms=100, autoplay_delay_shop_open_ms=125,
                   autoplay_double_click_guard_ms=700, background_keep_alive=True)
        write_json(config_path, cfg)
    account = user / "default" / str(account_id)
    account.mkdir(parents=True)
    write_json(account / "settings.save", {
        "language": "zhs", "fullscreen": False, "seen_ea_disclaimer": True, "skip_intro_logo": True,
        "volume_master": 0, "volume_bgm": 0, "volume_sfx": 0, "volume_ambience": 0,
        "mod_settings": {"mods_enabled": True, "mod_list": []},
    })
    write_json(account / "profile.save", {"schema_version": 2, "last_profile_id": 1})
    for profile in (account / "profile1", account / "modded" / "profile1"):
        save = profile / "saves"
        save.mkdir(parents=True)
        write_json(save / "progress.save", {"schema_version": 24, "enable_ftues": False})
        write_json(save / "prefs.save", {"upload_data": False, "mute_in_background": True})
    # SearchCapacity.Load falls back to 1000 MB for any unlisted value.
    if args.memory not in (100,250,500,750,1000,2500,5000):
        raise ValueError(f"Unsupported tree limit {args.memory} MB")
    (user / "coop-solver-window.cfg").write_text(
        f"[search]\ncores={args.cores}\ntree_limit_mb={args.memory}\n", encoding="utf-8",
    )
    return game, user, local, temp


def summarize(case, scratch, events):
    errors = [e for e in events if e["kind"] in ERRORS]
    if os.getenv("COOP_BATCH_SWITCH_PLAYBACK") == "1":
        pending = None
        confirmed = 0
        for e in events:
            if e["kind"] == "switch-off":
                pending = e
                manual = False
            elif pending and e["kind"] == "manual-follow":
                manual = True
            elif pending and e["kind"] == "switch-on":
                confirmed += int(manual)
                before, after = pending["detail"]["loss"], e["detail"]["loss"]
                if before is not None and after is not None and after > before:
                    errors.append(dict(e, kind="switch-loss-increase", before=before))
                pending = None
        if not confirmed:
            errors.append({"kind":"missing-manual-resume", "battle":0, "detail":{}})
    # A new recommendation can replace a departed line before the HUD reports it.
    # Grade the recorded input as well, restricted to real automatic playback.
    playback = {"followed": 0, "ungraded": 0, "unexpected": 0}
    for event in events:
        if event["kind"] != "action" or event.get("phase") != 2:
            continue
        action = event["detail"]["detail"]
        if action.get("rejected") or action.get("followed") is False:
            playback["unexpected"] += 1
            errors.append(dict(event, kind="unexpected-action"))
        elif action.get("followed") is True:
            playback["followed"] += 1
        else:
            playback["ungraded"] += 1
    log = scratch / "game.log"
    if log.exists():
        with log.open(encoding="utf-8", errors="replace") as stream:
            for line in stream:
                if NATIVE_ERRORS.search(line) and not ADVISOR_VOCAB_MANIFEST_NOISE.search(line):
                    errors.append({"kind": "native-error", "battle": 0, "detail": {"error": line.strip()}})
    if os.getenv("COOP_BATCH_TREE_SAMPLES") == "1":
        write_json(case/"tree-samples.json", [e for e in events if e["kind"]=="search-sample"])
    terminal = next((e["detail"] for e in reversed(events) if e["kind"] == "run-end"), {})
    checkpoints = [e for e in events if e["kind"] in ("battle-start", "opening-pick", "playback-start", "battle-end",
                                                      "snapshot-check", "snapshot-target-changed")]
    starts = {e["battle"]:e["detail"] for e in checkpoints if e["kind"]=="battle-start"}
    for e in events:
        if e["kind"]!="search-sample" or e["battle"] not in starts:
            continue
        detail = e["detail"]
        checkpoint = starts[e["battle"]]
        if detail["managedMiB"] > checkpoint.get("peakManagedMiB", 0):
            checkpoint.update(peakManagedMiB=detail["managedMiB"], workAtPeak=detail["work"])
        checkpoint["peakCommittedMiB"] = max(checkpoint.get("peakCommittedMiB", 0), detail["committedMiB"])
    if not terminal:
        terminal = {"outcome": "process-exit"}
        errors.append({"kind": "missing-terminal", "battle": 0, "detail": {}})
    plays = {}
    for event in events:
        if event["kind"] == "native-card-play":
            card = event["detail"]["card"] + ("+" if event["detail"]["upgrade"] else "")
            plays[card] = plays.get(card, 0) + 1
    write_json(case / "result.json", {"terminal": terminal, "errors": len(errors),
                                     "battles": checkpoints, "playedCards": plays, "playback": playback})
    menus=[e for e in events if e["kind"]=="sample-menu"]
    if menus:
        write_json(case/"local-menus.json",menus)
    effects = [dict(battle=e["battle"], **e["detail"]) for e in events if e["kind"] == "effect"]
    if effects:
        write_json(case / "effects.json", effects)
    if not errors:
        return terminal, errors
    failed_battles = {e.get("battle") for e in errors}
    write_json(case / "errors.json", errors)
    with zipfile.ZipFile(case / "evidence.zip", "w", compression=zipfile.ZIP_DEFLATED) as evidence:
        for index in sorted(i for i in failed_battles if isinstance(i, int)):
            save = scratch / "snapshots" / f"{index}.save"
            if save.is_file():
                evidence.write(save, f"battle-{index}.save")
        related = [e for e in events if e.get("battle") in failed_battles or e["kind"] in ("run-start", "run-end")]
        evidence.writestr("events.json", json.dumps(related, ensure_ascii=False, indent=2))
        for log in ("game.log", "advisor-server.log", "native-stderr.log"):
            path = scratch / log
            if path.exists():
                with path.open("rb") as stream:
                    stream.seek(max(0, path.stat().st_size - RETAIN_LOG_BYTES))
                    evidence.writestr(log, stream.read(RETAIN_LOG_BYTES))
    return terminal, errors


@contextmanager
def isolated_game_directory(parent, prefix="coop-solo-run-"):
    # A mapped DLL can remain busy briefly even after the job reports zero
    # running processes. Retry only this invocation's own temporary directory.
    scratch = tempfile.TemporaryDirectory(prefix=prefix, dir=parent)
    try:
        yield scratch.name
    finally:
        for delay in (0.05, 0.15, 0.4, 0.8, 1.6, 3.2, 5, 10, None):
            try:
                scratch.cleanup()
                break
            except OSError as exc:
                if delay is None or getattr(exc, "winerror", None) not in (5, 32, 33):
                    raise
                time.sleep(delay)


def run_one(args, batch, role, index, probe):
    seed = args.seed if args.resume or args.exact_seed else f"{args.seed}{index:02d}"
    advisor_seed = f"{seed}:{role}:A{args.ascension}"
    case = batch / f"{index:02d}-{role.lower()}"
    case.mkdir()
    write_json(case / "inputs.json", {
        "role": role, "seed": seed, "gameMode": getattr(args,"game_mode","Standard"), "temperature": getattr(args,"temperature",1), "ascension": args.ascension,
        "weights": None if args.combat_only else args.weights[role].name,
        "advisorSamplingSeed": advisor_seed if args.sample_advisor and not args.combat_only else None,
        "transitionRange": [args.min_search, args.max_search], "cpu": args.cores, "memoryMb": args.memory,
    })
    # The game uses CreateProcess for the search worker. Leave room for the
    # nested compat executable even when evidence is stored in a deep folder.
    scratch_parent = batch
    while len(str(scratch_parent)) > 140:
        scratch_parent = scratch_parent.parent
    with isolated_game_directory(scratch_parent) as directory:
        scratch = Path(directory)
        within(scratch_parent, scratch)
        port = free_port()
        game, user, local, temp = stage_game(args, scratch, port, probe)
        if args.resume:
            for profile in ("modded/profile1", "profile1"):
                shutil.copy2(args.resume, user / "default" / "1" / profile / "saves/current_run.save")
        trace = scratch / "events.jsonl"
        write_json(scratch / "case.json", {"role": role, "seed": seed, "port": port})
        env = dict(os.environ, APPDATA=str(user.parent), LOCALAPPDATA=str(local),
                   TEMP=str(temp), TMP=str(temp),
                   COOP_TEST_TURN_ENGINE=str(int(bool(getattr(args,"native_mod",None)))),
                   COOP_NATIVE_CARDS=",".join(args.native_cards or []),
                   COOP_NATIVE_SLOT=str(args.native_potion_slot) if args.native_potion_slot is not None else "",
                   COOP_NATIVE_SECOND=str(int(args.native_second_turn)),
                   COOP_NATIVE_DUPLICATE=str(int(args.native_duplicate)),
                   COOP_NATIVE_TRACE=str(case) if args.native_trace else "",
                   COOP_BATCH_MEMORY_FILE=str(case / "memory.csv"),
                   COOP_BATCH_EVENTS=str(trace), COOP_BATCH_ROLE=role, COOP_BATCH_SEED=seed,
                   COOP_BATCH_SAVE=str(user / "default/1/modded/profile1/saves/current_run.save"),
                   COOP_BATCH_ASCENSION=str(args.ascension), COOP_BATCH_MIN=str(args.min_search),
                   COOP_BATCH_MAX=str(args.max_search), COOP_BATCH_MAX_BATTLES=str(args.max_battles),
                   COOP_BATCH_CHARACTER=role, COOP_BATCH_ADVISOR_SEED=advisor_seed,
                   COOP_BATCH_ADVISOR_TRACE=str(case / "advisor-choices.jsonl"),
                   COOP_BATCH_INSTANT=str(int(args.instant)),
                   COOP_BATCH_INTENTS=str(int(args.trace_intents)),
                   OMP_NUM_THREADS="1", MKL_NUM_THREADS="1", PYTHONDONTWRITEBYTECODE="1", PYTHONUTF8="1")
        mod = game / "mods" / "SpireAdvisor"
        processes = RunProcesses()
        events = []
        try:
            with (
                (scratch / "advisor-server.log").open("wb") as server_log,
                (scratch / "native-stderr.log").open("wb") as native_log,
            ):
                if not args.combat_only:
                    server = processes.start(
                        [str(args.inference_python), "-B", "-u", str(mod / "server/advisor_server.py"),
                         "--host", "127.0.0.1", "--port", str(port), "--device", "cpu",
                         "--ckpt", str(args.weights[role]), "--vocab-dir", str(mod / "vocab")],
                        cwd=mod, env=env, stdin=subprocess.DEVNULL,
                        stdout=server_log, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW,
                    )
                    until = time.monotonic()+50
                    while time.monotonic() < until and server.poll() is None:
                        try:
                            with socket.create_connection(("127.0.0.1", port), timeout=0.2):
                                break
                        except OSError:
                            time.sleep(0.25)
                    else:
                        raise RuntimeError("SpireAdvisor server failed to become ready")
                command = [str(game / "SlayTheSpire2.exe"), "--headless", "--audio-driver", "Dummy",
                           "--force-steam", "off", "-clientId", "1", "--max-fps", "60",
                           "--log-file", str(scratch / "game.log")]
                process = processes.start(command, cwd=game, env=env, stdin=subprocess.DEVNULL,
                                           stdout=subprocess.DEVNULL, stderr=native_log,
                                           creationflags=subprocess.CREATE_NO_WINDOW|subprocess.BELOW_NORMAL_PRIORITY_CLASS)
                deadline = time.monotonic() + args.run_seconds
                offset = 0
                def collect():
                    nonlocal offset
                    if not trace.is_file():
                        return
                    with trace.open("rb") as stream:
                        stream.seek(offset)
                        while line := stream.readline():
                            if not line.endswith(b"\n"):
                                break
                            offset = stream.tell()
                            event = json.loads(line)
                            events.append(event)
                            if event["kind"] in ("battle-start", "playback-start", "battle-end", "run-end"):
                                print(json.dumps({"role": role, **event}, ensure_ascii=False), flush=True)
                while process.poll() is None and time.monotonic() < deadline:
                    collect()
                    time.sleep(0.4)
                if process.poll() is None:
                    processes.close()
                    events.append({"kind": "harness-error", "battle": events[-1]["battle"] if events else 0,
                                   "detail": {"error": "run timeout"}})
                collect()
        except Exception as exc:
            events.append({"kind": "harness-error", "battle": events[-1]["battle"] if events else 0,
                           "detail": {"error": str(exc)}})
        finally:
            processes.close()
        terminal, errors = summarize(case, scratch, events)
        return {"role": role, "seed": seed, "terminal": terminal, "errors": len(errors), "case": case.name}


def compile_probe(args, batch, source):
    data = args.game / "data_sts2_windows_x86_64"
    probe = batch / "ResearchProbe.dll"
    ps = shutil.which("pwsh") or shutil.which("powershell")
    if not ps:
        raise RuntimeError("PowerShell is required to compile the isolated game probe")
    command = """
      $ErrorActionPreference='Stop'
      . $env:COOP_COMPILER
      Compile-GameLibrary -Compiler (Get-GameCSharpCompiler) -GameData $env:COOP_GAME_DATA `
        -Destination $env:COOP_PROBE -Sources @($env:COOP_PROBE_SOURCE,$env:COOP_BINDINGS,$env:COOP_NATIVE_FIELDS,$env:COOP_RNG_AUDIT)
    """
    subprocess.run([ps, "-NoProfile", "-Command", command], check=True, env=dict(
        os.environ, COOP_COMPILER=str(ROOT / "scripts/game-compiler.ps1"), COOP_GAME_DATA=str(data),
        COOP_PROBE=str(probe), COOP_PROBE_SOURCE=str(source),
        COOP_RNG_AUDIT=str(ROOT / "tests/NativeDifferential/RngAudit.cs"),
        COOP_NATIVE_FIELDS=str(ROOT / "tests/NativeDifferential/NativeFields.cs"),
        COOP_BINDINGS=str(ROOT / "tests/SoloBatch/AdvisorBindings.cs"),
    ))
    return probe


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, required=True)
    parser.add_argument("--package", type=Path, required=True)
    parser.add_argument("--ritsu", type=Path, help="Use an explicit external RitsuLib directory with an isolated game")
    parser.add_argument("--baselib", type=Path, help="Also test with the directory containing BaseLib.json")
    parser.add_argument("--models", type=Path, default=Path(os.environ["LOCALAPPDATA"]) / "SpireAdvisor" / "models")
    parser.add_argument("--inference-python", type=Path, default=Path.home() / ".spireadvisor/venv/Scripts/python.exe")
    parser.add_argument("--output", type=Path, default=ROOT / "work" / "solo-batch")
    parser.add_argument("--characters", nargs="+", choices=ROLES, default=list(ROLES))
    parser.add_argument("--runs-per-character", type=int, default=1)
    parser.add_argument("--seed", default="COOPBATCH")
    parser.add_argument("--exact-seed", action="store_true", help="Reuse a recorded run seed without appending a batch index")
    parser.add_argument("--ascension", type=int, default=None, choices=range(11))
    parser.add_argument("--sample-advisor", action=argparse.BooleanOptionalAction, default=True,
                        help="Sample legal noncombat decisions using SpireAdvisor's probabilities")
    parser.add_argument("--min-search", type=int, default=1_000_000)
    parser.add_argument("--max-search", type=int, default=3_000_000)
    parser.add_argument("--cores", type=int, default=4)
    parser.add_argument("--memory", type=int, default=500)
    parser.add_argument("--run-seconds", type=int, default=3600)
    parser.add_argument("--max-battles", type=int, default=0, help="0 tests until victory, defeat, or a blocker")
    parser.add_argument("--resume", type=Path, help="Read an opening save from an evidence archive into the isolated profile")
    parser.add_argument("--combat-only", action="store_true", help="Replay just the saved battle without starting inference")
    parser.add_argument("--instant", action=argparse.BooleanOptionalAction, default=True)
    parser.add_argument("--native-cards",nargs="+")
    parser.add_argument("--native-potion-slot", type=int)
    parser.add_argument("--native-second-turn", action="store_true")
    parser.add_argument("--native-duplicate", action="store_true")
    parser.add_argument("--native-trace",action="store_true")
    parser.add_argument("--trace-intents", action="store_true", help="Keep native intent, stun, and damage events for a failed battle")
    parser.add_argument("--game-mode", choices=["Standard","Dread","Blitz"], default="Standard")
    parser.add_argument("--temperature", type=float, choices=[1,2,3,5], default=1)
    parser.add_argument("--local-menus", action="store_true", help="Sample visible choices without SpireAdvisor")
    parser.add_argument("--switch-playback", action="store_true", help="Interrupt autoplay, follow the recommendation manually and resume at least once")
    parser.add_argument("--native-mod", type=Path, help="Gameplay mod manifest in a dedicated mod folder. Test the native playback button in isolation.")
    parser.add_argument("--native-simulations", type=int, default=3, help="Completed native simulations before playback")
    args = parser.parse_args()
    if args.native_mod:
        args.native_mod=args.native_mod.resolve(strict=True)
        if not args.native_mod.is_file() or args.native_mod.suffix.lower()!=".json" or not args.native_mod.with_suffix(".dll").is_file():
            parser.error("--native-mod expects a manifest and its sibling DLL")
        if args.native_trace or args.native_simulations<1:
            parser.error("Native playback needs a positive simulation budget and no scripted native trace")
        with zipfile.ZipFile(args.package) as package:
            if "CoopSolver/native/Engine.dll" not in package.namelist():
                parser.error("Native playback requires the local turn engine build")
        args.min_search=args.max_search=args.native_simulations
    if args.native_cards and not (args.native_trace and args.resume and args.combat_only):
        parser.error("card probe requires isolated native combat trace")
    if args.native_potion_slot is not None and (args.native_potion_slot<0 or not (args.native_trace and args.resume and args.combat_only)):
        parser.error("potion probe requires a nonnegative slot, --native-trace --resume and --combat-only")
    if (args.native_second_turn or args.native_duplicate) and args.native_potion_slot is None:
        parser.error("specify --native-potion-slot")
    if not args.resume and os.getenv("COOP_SOAK_RESERVE") == "1":
        import importlib
        importlib.import_module("multi-batch").replay_saved_battles(args)
        if (args.output.resolve().parent / "STOP").exists():
            return 0
    if args.resume:
        args.game_mode = json.loads(args.resume.read_bytes()).get("game_mode", "standard").title()
    if args.switch_playback:
        os.environ["COOP_BATCH_SWITCH_PLAYBACK"]="1"
    if args.local_menus:
        if args.game_mode != "Standard": parser.error("Local menus need a standard run")
        args.combat_only = True
        os.environ["COOP_BATCH_LOCAL_MENUS"]="1"
    if args.ascension is None: args.ascension = 5 if args.game_mode=="Blitz" else 10
    if args.game_mode == "Dread":
        args.ascension = 10
    if args.game_mode == "Blitz":
        if not 0 <= args.ascension <= 5: parser.error("Blitz supports A0 to A5")
    os.environ.update(COOP_BATCH_GAME_MODE=args.game_mode, COOP_BATCH_TEMPERATURE=str(args.temperature))
    if args.exact_seed and (len(args.characters) != 1 or args.runs_per_character != 1):
        parser.error("--exact-seed requires a single run of one character.")
    if os.name != "nt" or not 1 <= args.min_search <= args.max_search or args.runs_per_character < 1:
        parser.error("This runner requires Windows, a positive search range, and at least one run.")
    for key in ("game", "package"):
        setattr(args, key, getattr(args, key).resolve(strict=True))
    try:
        check_package(args.game, args.package)
    except (ValueError, zipfile.BadZipFile) as exc:
        parser.error(str(exc))
    if args.ritsu:
        args.ritsu = args.ritsu.resolve(strict=True)
    if args.baselib:
        args.baselib = args.baselib.resolve()
        if not all((args.baselib / name).is_file() for name in ("BaseLib.json", "BaseLib.dll")):
            parser.error("--baselib requires BaseLib.json and BaseLib.dll")
        manifest = json.loads((args.baselib / "BaseLib.json").read_bytes())
        if manifest.get("id") != "BaseLib" or not manifest.get("version"):
            parser.error("Invalid BaseLib manifest")
    if args.resume:
        if len(args.characters) != 1 or args.runs_per_character != 1:
            parser.error("--resume requires exactly one character and run")
        args.resume=args.resume.resolve(strict=True)
    if args.combat_only and not args.local_menus:
        if not args.resume:
            parser.error("--combat-only requires a saved battle via --resume")
        args.max_battles=1
    args.weights = {}
    if not args.combat_only:
        args.models = args.models.resolve(strict=True)
        args.inference_python = args.inference_python.resolve(strict=True)
        for role in args.characters:
            args.weights[role] = model_for(args.models, role, args.game_mode)
            if not args.weights[role]:
                parser.error(f"No local model for {role} in {args.models}")
    args.output.mkdir(parents=True, exist_ok=True)
    batch = args.output.resolve() / dt.datetime.now().strftime("%Y%m%d-%H%M%S-%f")
    batch.mkdir()
    with args.package.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    build = {"package": str(args.package), "sha256": digest, "game": str(args.game),
             "release": json.loads((args.game/"release_info.json").read_bytes())}
    if args.native_trace:
        build["native_game_sha256"]=hashlib.sha256((args.game/"data_sts2_windows_x86_64/sts2.dll").read_bytes()).hexdigest()
    if args.native_mod:
        build["nativeGameplayMod"]=args.native_mod.name
    if args.baselib:
        build["baselib"] = manifest["version"]
    write_json(batch / "build.json", build)
    print(f"Batch directory: {batch}", flush=True)
    with isolated_game_directory(batch, prefix="probe-") as scratch:
        probe = compile_probe(args, Path(scratch), ROOT / "tests/SoloBatch/ResearchProbe.cs")
        return run_batch(args, batch, probe)


def run_batch(args, batch, probe):
    results = []
    for index, role in enumerate(args.characters * args.runs_per_character, start=1):
        try:
            result = run_one(args, batch, role, index, probe)
        except (OSError, RuntimeError, subprocess.SubprocessError, zipfile.BadZipFile) as error:
            case = batch / f"{index:02d}-{role.lower()}"
            case.mkdir(exist_ok=True)
            failure = {"kind": "harness-error", "battle": 0, "detail": {"error": str(error)}}
            # A cleanup failure must not discard a completed fight or any
            # gameplay errors already archived by summarize().
            existing = case / "result.json"
            previous = case / "errors.json"
            report = json.loads(existing.read_bytes()) if existing.exists() else {
                "terminal": {"outcome": "harness-error"}, "battles": []}
            failures = json.loads(previous.read_bytes()) if previous.exists() else []
            failures.append(failure)
            write_json(previous, failures)
            report["errors"] = len(failures)
            write_json(existing, report)
            result = {"role": role, "seed": args.seed if args.resume or args.exact_seed else f"{args.seed}{index:02d}",
                      "terminal": report["terminal"], "errors": len(failures), "case": case.name}
        results.append(result)
        write_json(batch / "summary.json", results)
        if result["errors"]:
            with (batch/"errors.jsonl").open("a", encoding="utf-8") as stream:
                for error in json.loads((batch/result["case"]/"errors.json").read_text(encoding="utf-8")):
                    stream.write(json.dumps({"role": role, "case": result["case"], **error}, ensure_ascii=False)+"\n")
    return int(any(item["errors"] for item in results))


if __name__ == "__main__":
    sys.exit(main())
