#!/usr/bin/env python3
"""Check connection-conformance.json against the copy of the SDK connection contract's manifest.

The contract says what every Couch SDK does when a player connects, drops,
comes back or leaves. This package builds none of it yet, and the table says so
rule by rule. Fails when the copy isn't the pinned one, the contract versions
differ, a rule is missing or unknown, or a status has no explanation.

A rule can't be "built" until this script also checks the case that proves it,
as the Godot and web SDKs' checks do.
"""

from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
NOTES = {"not-built": "today", "not-applicable": "why"}
OPTIONAL_SCOPES = ("host-authoritative", "webrtc", "rollback")


def main() -> int:
    table = json.loads((ROOT / "connection-conformance.json").read_text(encoding="utf-8"))
    copy = (ROOT / table["manifest"]["copy"]).read_bytes()
    manifest = json.loads(copy)
    rules = {rule["id"]: rule["scope"] for rule in manifest["rules"]}
    problems = []
    if hashlib.sha256(copy).hexdigest() != table["manifest"]["sha256"]:
        problems.append(f"{table['manifest']['copy']} is not the pinned manifest")
    if table["contractVersion"] != manifest["contractVersion"]:
        problems.append(f"the table is for contract version {table['contractVersion']}, the manifest is {manifest['contractVersion']}")
    problems += [f"{rule}: missing from the table" for rule in rules if rule not in table["rules"]]
    for rule, entry in table["rules"].items():
        if rule not in rules:
            problems.append(f"{rule}: not a rule of the manifest")
        elif entry["status"] not in NOTES:
            problems.append(f"{rule}: {entry['status']} can't be claimed: this script doesn't check cases yet")
        elif not entry.get(NOTES[entry["status"]]):
            problems.append(f"{rule}: {entry['status']} needs a \"{NOTES[entry['status']]}\" note")
        elif entry["status"] == "not-applicable" and rules[rule] not in OPTIONAL_SCOPES:
            problems.append(f"{rule}: {rules[rule]} rules can't be not-applicable")
    for problem in problems:
        print(problem, file=sys.stderr)
    if not problems:
        missing = sum(entry["status"] == "not-built" for entry in table["rules"].values())
        print(f"Connection conformance OK: contract version {manifest['contractVersion']}, {missing} of {len(rules)} rules not built.")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
