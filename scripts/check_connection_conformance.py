#!/usr/bin/env python3
"""Check connection-conformance.json against the pinned SDK connection contract.

The contract (couch-netcode-fixtures connection/manifest.json, and the shared
scenarios in connection/scenarios.json) says what every Couch SDK does when a
player connects, drops, comes back or leaves. This package copies both files
at the commit the table pins. Fails when:

- a copy isn't the pinned file, or the contract versions differ;
- a manifest rule is missing from the table, or the table lists an unknown one;
- a status is unknown, a partial or not-built rule has no "today" note, or a
  not-applicable rule has no "why" or is a rule every SDK must meet;
- a built rule names no scenario, or names one the scenarios copy doesn't
  have or that doesn't show that rule (the scenarios themselves run in
  Tests~/ConnectionScenarios, which CI runs);
- a constant or a word in Runtime/Net differs from the manifest, or a manifest
  constant is neither mapped nor listed in "unmapped".
"""

from __future__ import annotations

import hashlib
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
NOTES = {"partial": "today", "not-built": "today", "not-applicable": "why"}
OPTIONAL_SCOPES = ("host-authoritative", "webrtc", "rollback")
SOURCES = sorted((ROOT / "Runtime" / "Net").glob("*.cs"))


def flatten(prefix: str, value, out: dict) -> None:
    """The manifest's constants as dotted keys; lists stay whole."""
    if isinstance(value, dict) and prefix in ("", "rosterStatuses", "timingsMs", "limits", "words"):
        for key, inner in value.items():
            flatten(f"{prefix}.{key}" if prefix else key, inner, out)
    else:
        out[prefix] = value


def csharp_constants() -> dict:
    """Every `const int`, `const string` and `string[]` (new[] { ... }) named in Runtime/Net."""
    found: dict = {}
    for path in SOURCES:
        text = path.read_text(encoding="utf-8")
        for name, raw in re.findall(r"const int (\w+) = ([0-9_]+);", text):
            found[name] = int(raw.replace("_", ""))
        for name, raw in re.findall(r'const string (\w+) = ("(?:[^"\\]|\\.)*");', text):
            found[name] = json.loads(raw)
        for name, raw in re.findall(r"(\w+) = new\[\] \{([^}]*)\};", text):
            found[name] = [json.loads(item) for item in re.findall(r'"(?:[^"\\]|\\.)*"', raw)]
    return found


def main() -> int:
    table = json.loads((ROOT / "connection-conformance.json").read_text(encoding="utf-8"))
    pinned = table["manifest"]
    copy = (ROOT / pinned["copy"]).read_bytes()
    manifest = json.loads(copy)
    scenarios_copy = (ROOT / pinned["scenarios"]["copy"]).read_bytes()
    scenarios = {s["id"]: s for s in json.loads(scenarios_copy)["scenarios"]}
    rules = {rule["id"]: rule["scope"] for rule in manifest["rules"]}
    problems = []
    if hashlib.sha256(copy).hexdigest() != pinned["sha256"]:
        problems.append(f"{pinned['copy']} is not the pinned manifest")
    if hashlib.sha256(scenarios_copy).hexdigest() != pinned["scenarios"]["sha256"]:
        problems.append(f"{pinned['scenarios']['copy']} is not the pinned scenarios")
    if table["contractVersion"] != manifest["contractVersion"]:
        problems.append(f"the table is for contract version {table['contractVersion']}, the manifest is {manifest['contractVersion']}")

    problems += [f"{rule}: missing from the table" for rule in rules if rule not in table["rules"]]
    for rule, entry in table["rules"].items():
        status = entry["status"]
        if rule not in rules:
            problems.append(f"{rule}: not a rule of the manifest")
        elif status == "built":
            named = entry.get("scenarios") or []
            if not named:
                problems.append(f"{rule}: built needs the scenarios that show it")
            for sid in named:
                if sid not in scenarios:
                    problems.append(f"{rule}: no scenario {sid} in {pinned['scenarios']['copy']}")
                elif rule not in scenarios[sid]["rules"]:
                    problems.append(f"{rule}: scenario {sid} doesn't show this rule")
        elif status not in NOTES:
            problems.append(f"{rule}: unknown status {status}")
        elif not entry.get(NOTES[status]):
            problems.append(f"{rule}: {status} needs a \"{NOTES[status]}\" note")
        elif status == "not-applicable" and rules[rule] not in OPTIONAL_SCOPES:
            problems.append(f"{rule}: {rules[rule]} rules can't be not-applicable")

    expected: dict = {}
    flatten("", manifest["constants"], expected)
    found = csharp_constants()
    mapped = table.get("constants", {})
    unmapped = table.get("unmapped", {})
    for key, value in expected.items():
        if key in unmapped:
            continue
        name = mapped.get(key)
        if name is None:
            problems.append(f"constant {key}: neither mapped nor unmapped")
        elif name not in found:
            problems.append(f"constant {key}: {name} isn't in Runtime/Net")
        elif found[name] != value:
            problems.append(f"constant {key}: {name} is {found[name]!r}, the manifest says {value!r}")
    problems += [f"constant {key}: not in the manifest" for key in [*mapped, *unmapped] if key not in expected]

    for problem in problems:
        print(problem, file=sys.stderr)
    if not problems:
        counts = {s: sum(e["status"] == s for e in table["rules"].values()) for s in ("built", "partial", "not-built", "not-applicable")}
        print(f"Connection conformance OK: contract version {manifest['contractVersion']}, " + ", ".join(f"{n} {s}" for s, n in counts.items() if n) + f" of {len(rules)} rules.")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
