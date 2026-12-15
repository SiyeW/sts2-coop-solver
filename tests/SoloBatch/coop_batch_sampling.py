"""Sample the probabilities returned by the isolated Advisor server."""

import json
import math
import os
import random
from functools import lru_cache

seed = os.environ["COOP_BATCH_ADVISOR_SEED"]
_rng = random.Random(seed)


@lru_cache(maxsize=1)
def multiplayer_cards():
    with open(os.environ["COOP_BATCH_CATALOG"], encoding="utf-8-sig") as stream:
        cards = json.load(stream)["categories"]["card"]
    return {
        int(key)
        for key, variants in cards.items()
        if any(v["multiplayer_constraint"] == "MultiplayerOnly" for v in variants)
    }


def classify(frame, legal):
    from spire.schema import (
        ActionCol,
        CardCol,
        G,
        Kind,
        OptionCol,
        OptionKind,
        Table,
        Verb,
    )

    kind = Kind(frame.gvals[G.KIND])
    if frame.n_seats != 1 or frame.gvals[G.ACTING_SEAT] != 0:
        raise ValueError("Advisor received an unprojected multiplayer frame")
    actions = frame.tables[Table.ACTIONS]
    options = frame.tables[Table.OPTIONS]
    cards = frame.tables[Table.CARDS]
    special = set()
    for row in legal:
        action = actions[row]
        table, item = int(action[ActionCol.SRC_TABLE]), int(action[ActionCol.SRC_ROW])
        if table == Table.OPTIONS and 0 <= item < len(options):
            entry = options[item]
            if os.getenv("COOP_BATCH_CATALOG") and entry[OptionCol.KIND] == OptionKind.EVENT_OPTION and entry[OptionCol.KEY_ID] == 1:
                special.add(row)
            table, item = int(entry[OptionCol.REF_TABLE]), int(entry[OptionCol.REF_ROW])
        if (
            table == Table.CARDS
            and 0 <= item < len(cards)
            and (action[ActionCol.VERB] == Verb.PICK_OFFER_CARD or kind == Kind.SHOP)
        ):
            card = int(cards[item, CardCol.CARD_ID])
            if os.getenv("COOP_BATCH_CATALOG") and (card == 1 or card in multiplayer_cards()):
                special.add(row)
    if kind == Kind.SHOP and os.getenv("COOP_BATCH_GAME_MODE") == "Blitz":
        # The six entries all have key 1. Exclude Proceed while any pick is available.
        offers = {row for row in legal if actions[row][ActionCol.VERB] == Verb.CHOOSE_OPTION
                  and actions[row][ActionCol.SRC_TABLE] == Table.OPTIONS
                  and options[int(actions[row][ActionCol.SRC_ROW])][OptionCol.KIND] == OptionKind.SHOP_ENTRY}
        if offers:
            return "BLITZ_SHOP", offers
    return kind.name, special


def prioritize(actions, frame=None, character=None):
    legal = {action["row"]: index for index, action in enumerate(actions) if not action["banned"]}
    if not legal:
        raise ValueError("Advisor returned no legal action")
    kind = "UNKNOWN"
    metadata = {}
    special = set()
    if frame is not None:
        if character != os.environ["COOP_BATCH_CHARACTER"]:
            raise ValueError(f"Wrong character for local seat: {character}")
        kind, special = classify(frame, legal)
        metadata.update(kind=kind, character=character, step=frame.step_id)
    first = actions[0]["row"]
    base = float(os.getenv("COOP_BATCH_TEMPERATURE","1"))
    temp = (1 + (base-1)*0.15 if kind in ("MAP","REST") else
            1 + (base-1)*0.55 if kind in ("SHOP","EVENT") else base)
    metadata.update(temperature=temp)
    if kind == "BLITZ_SHOP":
        legal = {k:v for k,v in legal.items() if k in special}
        metadata.update(fallback="blitz-uniform")
    regular = [row for row in legal if row not in special]
    weights = [actions[legal[row]]["prob"] for row in regular]
    if any(not math.isfinite(p) or p < 0 for p in weights):
        raise ValueError("Advisor returned an invalid probability")
    weights = [p**(1/temp) for p in weights]
    mass = 0.0
    if special:
        mass = _rng.uniform(0.10, 0.40) if regular else 1.0
        metadata.update(specialRows=sorted(special), specialMass=mass)
    if special and _rng.random() < mass:
        selected = _rng.choice(sorted(special))
        chance = mass / len(special)
    elif sum(weights) > 0:
        selected = _rng.choices(regular, weights=weights, k=1)[0]
        chance = (1 - mass) * weights[regular.index(selected)] / sum(weights)
    elif frame is not None:
        selected = _rng.choice(regular)
        chance = (1 - mass) / len(regular)
        metadata["fallback"] = "no-positive-weight"
    else:
        raise ValueError("Advisor returned no legal positive-probability action")
    # The client executes the first row. Keep the same choice for the server's history.
    action = actions.pop(legal[selected])
    actions.insert(0, action)
    with open(os.environ["COOP_BATCH_ADVISOR_TRACE"], "a", encoding="utf-8") as trace:
        trace.write(
            json.dumps(
                {
                    "seed": seed,
                    "first": first,
                    "selected": selected,
                    "probability": action["prob"],
                    "sampleProbability": chance,
                    "eligible": sum(p > 0 for p in weights) + len(special),
                    **metadata,
                }
            )
            + "\n"
        )
    return selected
