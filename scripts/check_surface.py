#!/usr/bin/env python3
"""Verify every public Unity SDK member is documented in README.md or listed as plumbing."""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

CLASSES: dict[str, tuple[str, str]] = {
    "": ("Runtime/CouchGamesSdk.cs", "CouchGamesSdk"),
    "Lobby": ("Runtime/CouchGamesLobby.cs", "CouchGamesLobby"),
    "WebRtc": ("Runtime/CouchGamesWebRtc.cs", "CouchGamesWebRtc"),
    "Experience": ("Runtime/CouchGamesExperience.cs", "CouchGamesExperience"),
}

PUBLIC_MEMBER_RE = re.compile(
    r"\bpublic\s+(?!sealed\b|class\b|enum\b)"
    r"(?:static\s+|readonly\s+|event\s+|const\s+|async\s+)*"
    r"[\w<>\[\],.?\s]+?\s+([A-Z]\w*)\s*(?:<[^>]*>)?\s*(?:\(|=>|=|$)"
)
IDENTIFIER_RE = re.compile(r"[A-Za-z_]\w*")
FENCE_RE = re.compile(r"^\s{0,3}(`{3,}|~{3,})")
HEADING_RE = re.compile(r"^\s{0,3}#{1,6}\s+(.+?)(?:\s+#+\s*)?$")
CODESPAN_RE = re.compile(r"(`+)([^`]|(?!(?<!`)\1(?!`)).)*?\1")


def class_body(text: str, class_name: str) -> str:
    match = re.search(rf"\bclass\s+{re.escape(class_name)}\b", text)
    if not match:
        raise RuntimeError(f"class {class_name} not found")
    open_idx = text.index("{", match.start())
    depth = 0
    for idx in range(open_idx, len(text)):
        ch = text[idx]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return text[open_idx + 1 : idx]
    return text[open_idx + 1 :]


def public_members(body: str) -> list[str]:
    names: list[str] = []
    depth = 0
    line = ""

    def collect(declaration: str) -> None:
        m = PUBLIC_MEMBER_RE.search(declaration.strip())
        if m:
            names.append(m.group(1))

    for ch in body:
        if ch == "{":
            if depth == 0:
                collect(line)
            depth += 1
            line = ""
        elif ch == "}":
            depth -= 1
            line = ""
        elif ch in (";", "\n"):
            if depth == 0:
                collect(line)
            line = ""
        else:
            line += ch
    return names


def extract_unity_surface(root: Path) -> dict[str, set[str]]:
    surface: dict[str, set[str]] = {}
    for namespace, (rel_path, class_name) in CLASSES.items():
        file_path = root / rel_path
        names: set[str] = set()
        if file_path.exists():
            body = class_body(file_path.read_text(encoding="utf-8"), class_name)
            names.update(public_members(body))
        surface[namespace] = names
    return surface


def add_identifiers(text: str, into: set[str]) -> None:
    into.update(IDENTIFIER_RE.findall(text))


def add_member_like_table_text(
    cell_text: str, into: set[str], allow_bare_single: bool
) -> None:
    trimmed = cell_text.strip()
    if allow_bare_single and re.fullmatch(
        r"[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)?(?:\([^)]*\))?", trimmed
    ):
        add_identifiers(trimmed, into)
        return
    for match in re.finditer(r"\b([A-Za-z_]\w*)\s*\(", cell_text):
        into.add(match.group(1))
    for match in re.finditer(r"\b([A-Za-z_]\w*)\.([A-Za-z_]\w*)\b", cell_text):
        into.add(match.group(1))
        into.add(match.group(2))
    for match in re.finditer(r"\b([A-Za-z_]\w*)\b", cell_text):
        word = match.group(1)
        if (
            "_" in word
            or re.match(r"^[a-z][a-z0-9]*[A-Z]", word)
            or re.match(r"^[A-Z][a-z0-9]+[A-Z]", word)
        ):
            into.add(word)


def extract_doc_identifiers(markdown: str) -> set[str]:
    """Match identifiers in headings, code spans, fenced blocks, and table cells only."""
    identifiers: set[str] = set()
    lines = markdown.splitlines()
    fence_char: str | None = None
    fence_len = 0
    in_table = False

    for idx, line in enumerate(lines):
        if fence_char is not None:
            close_m = re.match(rf"^\s{{0,3}}({re.escape(fence_char)}{{{fence_len},}})\s*$", line)
            if close_m:
                fence_char = None
                fence_len = 0
            else:
                add_identifiers(line, identifiers)
            continue

        fence_m = FENCE_RE.match(line)
        if fence_m:
            marker = fence_m.group(1)
            fence_char = marker[0]
            fence_len = len(marker)
            in_table = False
            continue

        heading_m = HEADING_RE.match(line)
        if heading_m:
            add_identifiers(heading_m.group(1), identifiers)
            in_table = False
            continue

        # Codespans anywhere in markdown (paragraphs, lists, headings, tables)
        for cs_m in re.finditer(r"(`+)(.+?)\1", line):
            add_identifiers(cs_m.group(2), identifiers)

        stripped = line.strip()
        is_pipe_row = stripped.startswith("|") and stripped.endswith("|") and len(stripped) > 2
        if is_pipe_row:
            # Skip delimiter row (| --- | --- |)
            cells = [c.strip() for c in stripped[1:-1].split("|")]
            is_delim = all(re.fullmatch(r":?-{3,}:?", c) for c in cells if c)
            if is_delim:
                in_table = True
                continue
            allow_bare = in_table
            for cell in cells:
                if "`" not in cell:
                    add_member_like_table_text(cell, identifiers, allow_bare)
                else:
                    plain = re.sub(r"`+[^`]*`+", " ", cell)
                    add_member_like_table_text(plain, identifiers, False)
            if not in_table and idx + 1 < len(lines):
                next_s = lines[idx + 1].strip()
                if next_s.startswith("|"):
                    in_table = True
            continue

        in_table = False

    return identifiers


def main() -> int:
    surface = extract_unity_surface(ROOT)
    config_path = ROOT / "sdk-surface.json"
    if not config_path.exists():
        print("sdk-surface.json is missing", file=sys.stderr)
        return 2

    config = json.loads(config_path.read_text(encoding="utf-8"))
    plumbing = set(config.get("plumbing", []))
    overrides = (
        config["overrides"]
        if "overrides" in config and config["overrides"] is not None
        else {}
    )

    readme_path = ROOT / "README.md"
    if not readme_path.exists():
        print("README.md is missing", file=sys.stderr)
        return 2
    doc_ids = extract_doc_identifiers(readme_path.read_text(encoding="utf-8"))

    namespaces = {ns for ns in surface if ns}
    all_qualified = set()
    all_members = set()
    problems: list[str] = []

    for namespace, members in surface.items():
        for member in sorted(members):
            qualified = f"{namespace}.{member}" if namespace else member
            all_qualified.add(qualified)
            all_members.add(member)
            if member in plumbing or qualified in plumbing or member in namespaces:
                continue
            if member not in doc_ids:
                problems.append(
                    f"unity: {qualified} is public but not documented in README.md"
                )

    for entry in sorted(plumbing):
        if entry not in all_members and entry not in all_qualified:
            problems.append(
                f"unity: sdk-surface.json plumbing entry '{entry}' does not exist in extracted surface"
            )

    if not isinstance(overrides, dict):
        problems.append("unity: sdk-surface.json 'overrides' must be a JSON object")
    else:
        namespace_candidates = {
            "": ("",),
            "game": ("",),
            "lobby": ("Lobby",),
            "webrtc": ("WebRtc",),
            "experience": ("Experience",),
        }
        for key, target in sorted(overrides.items()):
            if not isinstance(key, str) or not key or not isinstance(target, str) or not target:
                problems.append(
                    f"unity: sdk-surface.json overrides entry '{key}' must have a non-empty key and string target"
                )
                continue
            candidates = (target, f"{target}Async", f"{target}Sync")
            if "." in target:
                matched = any(candidate in all_qualified for candidate in candidates)
            else:
                manifest_ns = key.split(".", 1)[0] if "." in key else ""
                ns_pool = namespace_candidates.get(manifest_ns, ("",))
                matched = any(
                    candidate in surface.get(ns, set())
                    for ns in ns_pool
                    for candidate in candidates
                )
            if not matched:
                problems.append(
                    f"unity: sdk-surface.json overrides maps '{key}' to '{target}', which does not exist in extracted surface"
                )

    if problems:
        print(
            f"Unity SDK surface check failed ({len(problems)}):\n"
            + "\n".join(f"- {p}" for p in problems),
            file=sys.stderr,
        )
        return 1

    total = sum(len(m) for m in surface.values())
    print(f"Unity SDK surface check passed: {total} public members verified against README.md and sdk-surface.json.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
