"""Inventory native combat events and locate their compact implementations."""

import argparse
from collections import Counter
import csv
import json
from pathlib import Path
import re


CATALOGS = {
    "Cards": ("Cards", "HotCustomCardId"),
    "Potions": ("Potions", "HotCustomPotionId"),
    "Relics": ("Relics", "HotRelicId"),
    "Powers": ("Powers", "HotPowerId"),
    "Monsters": ("Monsters", "HotMonsterId"),
}
GAME_HOOKS = re.compile(
    r"^(On(?:Play|Use|Chosen|Damage|Death)|Before|After|Modify|TryModify|Should|GenerateMoveStateMachine)"
)
COMMAND = re.compile(r"\.Core\.(Commands|Hooks)\.")


def read_catalog(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def compact_catalog(root):
    definitions = {}
    for kind, (file_name, enum) in CATALOGS.items():
        source = root / "Rules" / f"HotCatalog.{file_name}.cs"
        pattern = re.compile(rf'new\(\s*{enum}\.(\w+)\s*,\s*"([^"]+)"([^\n]*)')
        definitions[kind] = {
            name: (entry, sorted(set(re.findall(r"HotHookMask\.(\w+)", tail)) - {"None"}))
            for name, entry, tail in pattern.findall(source.read_text(encoding="utf-8-sig"))
        }
    return definitions


def code_references(root):
    references = {}
    for directory in ("Sim", "State", "Import", "Rules"):
        for path in sorted((root / directory).rglob("*.cs")):
            for number, text in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
                for match in set(re.findall(r"\b(Hot(?:Custom)?\w+Id\.\w+)\b", text)):
                    references.setdefault(match, []).append(f"{path.relative_to(root).as_posix()}:{number}")
    return references


def native_mirrors(vendor):
    registrations = {}
    for path in sorted((vendor / "Engine/InCombat/Mirrors").rglob("*.cs")):
        for number, text in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
            for action, model in re.findall(r"\b(Register\w*)<(\w+)>", text):
                location = f"{path.relative_to(vendor).as_posix()}:{number}"
                registrations.setdefault(model, []).append((action, location))
    return registrations


def native_hooks(model, types):
    hooks = {}
    current = model
    while current is not None and current["kind"] != "Models":
        for method in current["methods"]:
            name = method["name"]
            if not method["abstract"] and GAME_HOOKS.match(name) and (method["virtual"] or "Move" in name):
                # Resolve inherited overrides by their argument signature.
                key = method["signature"].split("::", 1)[-1]
                hooks.setdefault(key, (current["type"], method))
        current = types.get(current["baseType"])
    return hooks


def inventory(game, kernel):
    types = {model["type"]: model for model in game["models"]}
    compact_root = kernel / "Vendor/ReferenceHotKernel"
    definitions = compact_catalog(compact_root)
    references = code_references(compact_root)
    mirrors = native_mirrors(kernel / "Vendor")
    compact_monsters = (compact_root / "Sim/Content/HotMonsters.cs").read_text(encoding="utf-8-sig")
    replay_monsters = (kernel / "Vendor/Prediction/MonsterMoveEffects.cs").read_text(encoding="utf-8-sig")
    models = {}
    for model in types.values():
        kind = model["kind"]
        if model["abstract"] or kind == "Models":
            continue
        name = model["name"]
        entry, masks = definitions.get(kind, {}).get(name, (None, []))
        enum = CATALOGS[kind][1] if kind in CATALOGS else None
        hooks = {}
        for signature, (owner, method) in native_hooks(model, types).items():
            moves = []
            for move in method["moveConstructors"]:
                handler_type, _, handler_name = (move["handler"] or "").partition("::")
                handler = next((candidate for candidate in types.get(handler_type, {}).get("methods", [])
                                if candidate["name"] == handler_name), None)
                literal = f'"{move["id"]}"'
                moves.append({
                    **move,
                    "commands": [call for call in handler["calls"] if COMMAND.search(call)] if handler else [],
                    "handler_read": handler is not None,
                    "compact_literal": literal in compact_monsters,
                    "replay_literal": literal in replay_monsters,
                })
            hooks[signature] = {
                "owner": owner,
                "method": method["name"],
                "body": method["fingerprint"],
                "commands": [call for call in method["calls"] if COMMAND.search(call)],
                "selection": any("CardSelectCmd::" in call for call in method["calls"]),
                "fields": [field for field in method["fields"] if "::<>" not in field],
                "move_constructors": moves,
            }
        models[model["type"]] = {
            "kind": kind,
            "entry": entry,
            "compact_hook_masks": masks,
            "compact_references": references.get(f"{enum}.{name}", []),
            "replay_registrations": mirrors.get(name, []),
            "native_fields": model["fields"],
            "native_hooks": hooks,
        }
    return {"game": game["game"], "assembly_sha256": game["assemblySha256"], "models": models}


def compare(stable, beta):
    old, new = stable["models"], beta["models"]
    shared = old.keys() & new.keys()
    changes = {}
    for name in sorted(shared):
        a, b = old[name], new[name]
        ah, bh = a["native_hooks"], b["native_hooks"]
        added, removed = sorted(bh.keys() - ah.keys()), sorted(ah.keys() - bh.keys())
        changed = sorted(key for key in ah.keys() & bh.keys() if ah[key]["body"] != bh[key]["body"])
        old_fields = {(field["name"], field["type"], field["static"]) for field in a["native_fields"]}
        new_fields = {(field["name"], field["type"], field["static"]) for field in b["native_fields"]}
        if added or removed or changed or old_fields != new_fields:
            changes[name] = {
                "added_hooks": added, "removed_hooks": removed, "changed_bodies": changed,
                "added_fields": sorted(new_fields - old_fields), "removed_fields": sorted(old_fields - new_fields),
            }
    return {
        "beta_only": sorted(new.keys() - old.keys()),
        "stable_only": sorted(old.keys() - new.keys()),
        "changed": changes,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--stable-catalog", type=Path, required=True)
    parser.add_argument("--beta-catalog", type=Path, required=True)
    parser.add_argument("--stable-kernel", type=Path, required=True)
    parser.add_argument("--beta-kernel", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    stable = inventory(read_catalog(args.stable_catalog), args.stable_kernel)
    beta = inventory(read_catalog(args.beta_catalog), args.beta_kernel)
    changes = compare(stable, beta)
    payload = {"stable": stable, "beta": beta, "versions": changes}
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "coverage.json").write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    with (args.output / "native-hooks.tsv").open("w", encoding="utf-8", newline="") as file:
        rows = csv.writer(file, delimiter="\t")
        rows.writerow(("game", "kind", "model", "native hook", "game commands", "compact masks",
                       "compact reference count", "replay registration count"))
        for edition in (stable, beta):
            kinds = Counter(model["kind"] for model in edition["models"].values())
            print(edition["game"], dict(kinds), "native hooks",
                  sum(len(model["native_hooks"]) for model in edition["models"].values()))
            for name, model in edition["models"].items():
                for method in model["native_hooks"].values():
                    rows.writerow((edition["game"], model["kind"], name, method["method"],
                                   ", ".join(method["commands"]), ", ".join(model["compact_hook_masks"]),
                                   len(model["compact_references"]), len(model["replay_registrations"])))
    with (args.output / "monster-moves.tsv").open("w", encoding="utf-8", newline="") as file:
        rows = csv.writer(file, delimiter="\t")
        rows.writerow(("game", "monster", "move", "native handler", "constructor offset", "handler read",
                       "native direct commands", "compact move literal", "replay move literal"))
        for edition in (stable, beta):
            for name, model in edition["models"].items():
                if model["kind"] == "Monsters":
                    for hook in model["native_hooks"].values():
                        for move in hook["move_constructors"]:
                            rows.writerow((edition["game"], name, move["id"], move["handler"], move["offset"],
                                           move["handler_read"], ", ".join(move["commands"]),
                                           move["compact_literal"], move["replay_literal"]))
    print({key: len(value) for key, value in changes.items()})


if __name__ == "__main__":
    main()
