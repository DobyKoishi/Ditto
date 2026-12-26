#!/usr/bin/env python3
"""Lightweight repository guardrail checks for CI and local verification.

Enforces three Ditto engineering guardrails:
1. Strings.En.cs and Strings.ZhCn.cs have identical key sets (and no duplicates).
2. Zero U+2014 (em-dash) characters in guarded UI, docs, scripts, and CI files.
3. Zero target-cpu=native in Cargo configs, build scripts, and CI workflows.
"""

from __future__ import annotations

import pathlib
import re
import subprocess
import sys

REPO_ROOT = pathlib.Path(__file__).resolve().parents[2]

STRINGS_EN = REPO_ROOT / "launcher/src/Ditto.Core/Localization/Strings.En.cs"
STRINGS_ZH = REPO_ROOT / "launcher/src/Ditto.Core/Localization/Strings.ZhCn.cs"
KEY_PATTERN = re.compile(r'^\s*\["([^"]+)"\]\s*=')

EM_DASH = "\u2014"
EM_DASH_PREFIXES = ("launcher/", "docs/", "scripts/", ".github/")
EM_DASH_ROOT_SUFFIXES = (".md", ".txt")

TARGET_CPU_NATIVE_RE = re.compile(r"target-cpu\s*=\s*native", re.IGNORECASE)
TARGET_CPU_PREFIXES = (".cargo/", "scripts/", ".github/workflows/")
TARGET_CPU_EXACT_NAMES = {"Cargo.toml", "build.rs"}


def git_tracked_files() -> list[str]:
    output = subprocess.check_output(
        ["git", "ls-files", "-z"],
        cwd=REPO_ROOT,
    )
    return [path for path in output.decode("utf-8").split("\0") if path]


def extract_localization_keys(path: pathlib.Path) -> tuple[list[str], list[str]]:
    keys: list[str] = []
    seen: set[str] = set()
    duplicates: list[str] = []
    for line in path.read_text(encoding="utf-8").splitlines():
        match = KEY_PATTERN.match(line)
        if not match:
            continue
        key = match.group(1)
        if key in seen:
            duplicates.append(key)
        seen.add(key)
        keys.append(key)
    return keys, duplicates


def check_localization_symmetry() -> list[str]:
    errors: list[str] = []
    for path in (STRINGS_EN, STRINGS_ZH):
        if not path.is_file():
            errors.append(f"Missing localization file: {path.relative_to(REPO_ROOT)}")
    if errors:
        return errors

    en_keys, en_dups = extract_localization_keys(STRINGS_EN)
    zh_keys, zh_dups = extract_localization_keys(STRINGS_ZH)

    if not en_keys:
        errors.append("No localization keys parsed from Strings.En.cs")
    if not zh_keys:
        errors.append("No localization keys parsed from Strings.ZhCn.cs")
    if en_dups:
        errors.append(f"Duplicate keys in Strings.En.cs: {', '.join(sorted(set(en_dups)))}")
    if zh_dups:
        errors.append(f"Duplicate keys in Strings.ZhCn.cs: {', '.join(sorted(set(zh_dups)))}")

    en_set = set(en_keys)
    zh_set = set(zh_keys)
    only_en = sorted(en_set - zh_set)
    only_zh = sorted(zh_set - en_set)
    if only_en:
        errors.append(f"Keys present in Strings.En.cs but missing from Strings.ZhCn.cs ({len(only_en)}): {', '.join(only_en)}")
    if only_zh:
        errors.append(f"Keys present in Strings.ZhCn.cs but missing from Strings.En.cs ({len(only_zh)}): {', '.join(only_zh)}")

    if not errors:
        print(f"[PASS] Localization key symmetry: {len(en_set)} keys match in Strings.En.cs and Strings.ZhCn.cs")
    return errors


def is_em_dash_guarded(rel_path: str) -> bool:
    if rel_path.startswith(EM_DASH_PREFIXES):
        return True
    if "/" not in rel_path and rel_path.endswith(EM_DASH_ROOT_SUFFIXES):
        return True
    return False


def check_no_em_dash(tracked_files: list[str]) -> list[str]:
    errors: list[str] = []
    scanned = 0
    for rel_path in tracked_files:
        if not is_em_dash_guarded(rel_path):
            continue
        file_path = REPO_ROOT / rel_path
        if not file_path.is_file():
            continue
        try:
            text = file_path.read_text(encoding="utf-8")
        except UnicodeDecodeError:
            continue
        scanned += 1
        if EM_DASH in text:
            for lineno, line in enumerate(text.splitlines(), start=1):
                if EM_DASH in line:
                    errors.append(f"U+2014 (em-dash) found in {rel_path}:{lineno}")

    if not errors:
        print(f"[PASS] Zero U+2014 (em-dash) check: scanned {scanned} guarded files")
    return errors


def is_target_cpu_guarded(rel_path: str) -> bool:
    if rel_path.startswith(TARGET_CPU_PREFIXES):
        return True
    name = pathlib.PurePosixPath(rel_path).name
    if name in TARGET_CPU_EXACT_NAMES:
        return True
    return False


def check_no_target_cpu_native(tracked_files: list[str]) -> list[str]:
    errors: list[str] = []
    scanned = 0
    for rel_path in tracked_files:
        if not is_target_cpu_guarded(rel_path):
            continue
        file_path = REPO_ROOT / rel_path
        if not file_path.is_file():
            continue
        try:
            text = file_path.read_text(encoding="utf-8")
        except UnicodeDecodeError:
            continue
        scanned += 1
        for lineno, line in enumerate(text.splitlines(), start=1):
            if TARGET_CPU_NATIVE_RE.search(line):
                errors.append(f"Forbidden target-cpu=native found in {rel_path}:{lineno}")

    if not errors:
        print(f"[PASS] No target-cpu=native check: scanned {scanned} Cargo/build/CI files")
    return errors


def main() -> int:
    tracked_files = git_tracked_files()
    all_errors: list[str] = []
    all_errors.extend(check_localization_symmetry())
    all_errors.extend(check_no_em_dash(tracked_files))
    all_errors.extend(check_no_target_cpu_native(tracked_files))

    if all_errors:
        print("\nGuardrail check FAILED:", file=sys.stderr)
        for err in all_errors:
            print(f"  - {err}", file=sys.stderr)
        return 1

    print("\nAll guardrail checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
