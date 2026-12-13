"""Re-code one archived flight in a pilot node's archive folder (pilot #1818).

    python recode_archived_flight.py <archive folder> <from code> <to code> <repo>

<archive folder> is the node's archive\\flights folder (%LOCALAPPDATA%\\pilot2\\archive\\flights on a node).
Stdlib only. Run it with python, never python3, and only while the node is stopped or before a restart:
the node reads the folder once at start (FlightArchive's constructor) and never again.

It re-codes identifiers only, the fields the node keys a flight by (camelCase on disk, as PilotJsonContext writes them):
  Row.Code, Flight.Code, each leg's Flight, each card's Id (<code>c<n>), each card's Subject
  (flight/<code> or flight/<code>/<leg>), each choice's Target (the same shape) and each card's AboutCard
  (<code>c<n>). Flight.Branch and Flight.Worktree name a real git branch and a real folder, and free text
  (titles, reports, details) is history: those are kept, and every remaining occurrence of the old code in a
  kept field is printed.

It refuses, writing nothing, when <from>.json is missing, when <to>.json exists or any archive file already
holds <to> as a code, a leg's flight or a card id, or when the row's Repo is not <repo>. It keeps
<from>.json.pre-pil1818 as the backup (not *.json, so the node does not load it), writes <to>.json.tmp beside
the files, moves it into place, and then removes <from>.json.
"""

import json
import os
import re
import sys

BACKUP_SUFFIX = ".pre-pil1818"
FLIGHT_TARGET = "flight/"


def fail(message):
    print(f"refused: {message}", file=sys.stderr)
    sys.exit(2)


def card_id_pattern(code):
    # <code>c<n>, the code as stored: TIAN1c3 matches TIAN1, TIAN15c3 does not.
    return re.compile(r"^" + re.escape(code) + r"c(\d+)$")


def recode_card_id(value, old, new):
    if isinstance(value, str):
        m = card_id_pattern(old).match(value)
        if m:
            return f"{new}c{m.group(1)}"
    return value


def recode_target(value, old, new):
    # flight/<code> or flight/<code>/<rest>, compared ordinally as Verbs.FlightTarget and FlightMove.IsAbout do.
    if isinstance(value, str):
        whole = FLIGHT_TARGET + old
        if value == whole:
            return FLIGHT_TARGET + new
        if value.startswith(whole + "/"):
            return FLIGHT_TARGET + new + value[len(whole):]
    return value


def codes_held(archived):
    """Every code-like identifier a file holds: the codes, the legs' flights, and the flight part of the card ids."""
    held = set()
    row = archived.get("row") or {}
    flight = archived.get("flight") or {}
    for value in (row.get("code"), flight.get("code")):
        if isinstance(value, str):
            held.add(value.upper())
    for leg in archived.get("legs") or []:
        if isinstance(leg.get("flight"), str):
            held.add(leg["flight"].upper())
    for card in archived.get("cards") or []:
        m = re.match(r"^([A-Za-z]+\d+[a-e]?)c\d+$", card.get("id") or "")
        if m:
            held.add(m.group(1).upper())
    return held


def walk(node, path):
    """Yields (path, string) for every string in a JSON value."""
    if isinstance(node, dict):
        for key, value in node.items():
            yield from walk(value, f"{path}.{key}" if path else key)
    elif isinstance(node, list):
        for i, value in enumerate(node):
            yield from walk(value, f"{path}[{i}]")
    elif isinstance(node, str):
        yield path, node


def main(argv):
    if len(argv) != 5:
        print(__doc__, file=sys.stderr)
        sys.exit(1)
    folder, old_arg, new, repo = argv[1], argv[2], argv[3], argv[4]
    if not re.fullmatch(r"[A-Za-z0-9]+", old_arg) or not re.fullmatch(r"[A-Za-z0-9]+", new):
        fail("a flight code is letters and digits only")
    if not os.path.isdir(folder):
        fail(f"{folder} is not a folder")

    source = os.path.join(folder, old_arg + ".json")
    if not os.path.isfile(source):
        fail(f"{source} is missing")
    target = os.path.join(folder, new + ".json")
    if os.path.exists(target):
        fail(f"{target} already exists")
    backup = source + BACKUP_SUFFIX
    if os.path.exists(backup):
        fail(f"{backup} already exists (a patch ran before; put it back or remove it first)")

    for name in sorted(os.listdir(folder)):
        if not name.endswith(".json"):
            continue
        path = os.path.join(folder, name)
        try:
            with open(path, encoding="utf-8") as f:
                other = json.load(f)
        except (OSError, ValueError) as ex:
            fail(f"{path} cannot be read ({ex})")
        if new.upper() in codes_held(other):
            fail(f"{path} already holds {new}")

    with open(source, encoding="utf-8") as f:
        text = f.read()
    archived = json.loads(text)
    row = archived.get("row") or {}
    flight = archived.get("flight") or {}
    old = row.get("code")
    if not isinstance(old, str) or old.upper() != old_arg.upper():
        fail(f"{source}'s Row.Code is {old!r}, not {old_arg}")
    if row.get("repo") != repo:
        fail(f"{source}'s Repo is {row.get('repo')!r}, not {repo}")
    if flight.get("code") != old:
        fail(f"{source}'s Flight.Code is {flight.get('code')!r}, not {old}")

    changed = []

    def put(obj, key, value, where):
        if obj.get(key) != value:
            changed.append(f"{where}: {obj.get(key)} -> {value}")
            obj[key] = value

    put(row, "code", new, "Row.Code")
    put(flight, "code", new, "Flight.Code")
    for i, leg in enumerate(archived.get("legs") or []):
        if leg.get("flight") == old:
            put(leg, "flight", new, f"Legs[{i}].Flight ({leg.get('name')})")
    for i, card in enumerate(archived.get("cards") or []):
        put(card, "id", recode_card_id(card.get("id"), old, new), f"Cards[{i}].Id")
        put(card, "subject", recode_target(card.get("subject"), old, new), f"Cards[{i}].Subject ({card.get('id')})")
        if card.get("aboutCard") is not None:
            put(card, "aboutCard", recode_card_id(card.get("aboutCard"), old, new), f"Cards[{i}].AboutCard ({card.get('id')})")
        for j, choice in enumerate(card.get("choices") or []):
            put(choice, "target", recode_target(choice.get("target"), old, new), f"Cards[{i}].Choices[{j}].Target ({card.get('id')})")

    # Every occurrence of the old code left in a kept field: TIAN1 as a word, any case, not followed by a digit (so not TIAN15).
    mention = re.compile(r"(?<![A-Za-z0-9])" + re.escape(old) + r"(?![0-9])", re.IGNORECASE)
    kept = [(path, value) for path, value in walk(archived, "") if mention.search(value)]

    # The backup first, byte for byte, then the new file beside and moved into place, then the old one goes.
    with open(backup, "w", encoding="utf-8", newline="") as f:
        f.write(text)
    beside = target + ".tmp"
    with open(beside, "w", encoding="utf-8", newline="") as f:
        json.dump(archived, f, ensure_ascii=False, separators=(",", ":"))
    os.replace(beside, target)
    os.remove(source)

    print(f"{old} -> {new} in {folder} ({repo})")
    print(f"backup: {backup}")
    print(f"changed ({len(changed)}):")
    for line in changed:
        print(f"  {line}")
    print(f"kept, still naming {old} ({len(kept)}):")
    for path, value in kept:
        shown = value if len(value) <= 100 else value[:97] + "..."
        print(f"  {path}: {shown}")


if __name__ == "__main__":
    main(sys.argv)
