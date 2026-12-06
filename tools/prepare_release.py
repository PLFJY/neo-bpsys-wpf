#!/usr/bin/env python3
"""Resolve SmartBP module version policy from actual GitHub release history."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any

try:
    from .smartbp_component import (
        ComponentManifestError,
        read_component_version,
        read_version_at as read_component_version_at,
        replace_top_level_string_field,
    )
except ImportError:  # Direct execution from the tools directory.
    from smartbp_component import (
        ComponentManifestError,
        read_component_version,
        read_version_at as read_component_version_at,
        replace_top_level_string_field,
    )

ROOT = Path(__file__).resolve().parents[1]
FINGERPRINT_SCRIPT = ROOT / "tools" / "Get-SmartBpInputFingerprint.ps1"
TEMPLATE_PATH = "neo-bpsys-wpf.SmartBp.Module/component.json.template"


@dataclass(frozen=True)
class ReleaseRecord:
    tag: str
    commit: str
    module_version: str
    fingerprint: str
    is_draft: bool
    channel: str


def git(*args: str, check: bool = True) -> str:
    result = subprocess.run(["git", *args], cwd=ROOT, text=True, capture_output=True)
    if check and result.returncode:
        raise RuntimeError(f"git {' '.join(args)} failed: {result.stderr.strip()}")
    return result.stdout.strip()


def parse_version(value: str) -> tuple[int, int, int, int]:
    parts = value.split(".")
    if len(parts) not in (3, 4) or any(not part.isdigit() for part in parts):
        raise ValueError(f"ModuleVersion '{value}' is not yy.M.d or yy.M.d.n.")
    numbers = [int(part) for part in parts]
    if not 0 <= numbers[0] <= 99 or not 1 <= numbers[1] <= 12 or not 1 <= numbers[2] <= 31:
        raise ValueError(f"ModuleVersion '{value}' contains an invalid date segment.")
    if len(numbers) == 4 and numbers[3] < 1:
        raise ValueError(f"ModuleVersion '{value}' has an invalid fourth segment.")
    return tuple(numbers + ([0] if len(numbers) == 3 else []))  # type: ignore[return-value]


def format_version(version: tuple[int, int, int, int], include_fourth: bool = False) -> str:
    yy, month, day, revision = version
    base = f"{yy:02d}.{month}.{day}"
    return f"{base}.{revision}" if include_fourth or revision else base


def next_version(today: dt.date, historical: list[str]) -> str:
    today_version = (today.year % 100, today.month, today.day, 0)
    if not historical:
        return format_version(today_version)
    maximum = max(parse_version(value) for value in historical)
    maximum_date = maximum[:3]
    if today_version[:3] > maximum_date:
        return format_version(today_version)
    if today_version[:3] == maximum_date:
        return format_version((*maximum_date, maximum[3] + 1), include_fourth=True)
    return format_version((*maximum_date, maximum[3] + 1), include_fourth=True)


def get_fingerprint(commit: str) -> str:
    result = subprocess.run(
        ["pwsh", "-NoProfile", "-File", str(FINGERPRINT_SCRIPT), "-RepositoryRoot", str(ROOT), "-Commit", commit],
        cwd=ROOT,
        text=True,
        capture_output=True,
    )
    if result.returncode:
        raise RuntimeError(f"Could not fingerprint SmartBP inputs at {commit}: {result.stderr.strip()}")
    fingerprint = result.stdout.strip().splitlines()[-1] if result.stdout.strip() else ""
    if not re.fullmatch(r"[0-9a-fA-F]{64}", fingerprint):
        raise RuntimeError(f"SmartBP fingerprint helper returned an invalid value for {commit}.")
    return fingerprint.lower()


def read_version_at(commit: str) -> str:
    try:
        version = read_component_version_at(ROOT, commit)
        parse_version(version)
        return version
    except (ComponentManifestError, ValueError) as error:
        raise RuntimeError(f"Release commit {commit} has no valid SmartBP ModuleVersion source: {error}") from error


def api_json(url: str, token: str) -> Any:
    headers = {
        "Accept": "application/vnd.github+json",
        "User-Agent": "neo-bpsys-wpf-smartbp-release-automation",
        "X-GitHub-Api-Version": "2022-11-28",
    }
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(url, headers=headers)
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read())


def release_pages(repository: str, token: str) -> list[dict[str, Any]]:
    records: list[dict[str, Any]] = []
    page = 1
    while True:
        url = f"https://api.github.com/repos/{repository}/releases?per_page=100&page={page}"
        values = api_json(url, token)
        if not isinstance(values, list):
            raise RuntimeError("GitHub Releases API returned an unexpected response.")
        records.extend(values)
        if len(values) < 100:
            return records
        page += 1


def actual_commit(release: dict[str, Any], token: str, repository: str) -> str:
    tag = str(release.get("tag_name", ""))
    if tag:
        resolved = git("rev-parse", f"refs/tags/{tag}^{{commit}}", check=False)
        if re.fullmatch(r"[0-9a-fA-F]{40}", resolved):
            return resolved.lower()

        try:
            reference = api_json(
                f"https://api.github.com/repos/{repository}/git/ref/tags/{urllib.parse.quote(tag, safe='')}", token
            )
            for _ in range(8):
                target_object = reference.get("object") or {}
                sha = str(target_object.get("sha", ""))
                object_type = str(target_object.get("type", ""))
                if object_type == "commit" and re.fullmatch(r"[0-9a-fA-F]{40}", sha):
                    return sha.lower()
                if object_type != "tag" or not re.fullmatch(r"[0-9a-fA-F]{40}", sha):
                    break
                reference = api_json(f"https://api.github.com/repos/{repository}/git/tags/{sha}", token)
        except (urllib.error.HTTPError, urllib.error.URLError, TimeoutError, ValueError, AttributeError):
            pass

    target = str(release.get("target_commitish", ""))
    if re.fullmatch(r"[0-9a-fA-F]{40}", target):
        return target.lower()
    raise RuntimeError(
        f"Release '{tag}' contains SmartBpModule.7z but its actual tag commit cannot be resolved. "
        "The release history is ambiguous, so version preparation is blocked."
    )


def get_history(repository: str, token: str) -> list[ReleaseRecord]:
    history: list[ReleaseRecord] = []
    for release in release_pages(repository, token):
        assets = release.get("assets") or []
        asset_names = {str(asset.get("name", "")) for asset in assets}
        if "SmartBpModule.7z" not in asset_names:
            continue
        commit = actual_commit(release, token, repository)
        version = read_version_at(commit)
        fingerprint = get_fingerprint(commit)
        history.append(
            ReleaseRecord(
                tag=str(release.get("tag_name", "")),
                commit=commit,
                module_version=version,
                fingerprint=fingerprint,
                is_draft=bool(release.get("draft", False)),
                channel=str(release.get("name", "")),
            )
        )
    return history


def decide_version(current: str, fingerprint: str, history: list[ReleaseRecord], today: dt.date) -> tuple[str, bool, str]:
    parse_version(current)
    if not history:
        return current, False, "No historical release contains SmartBpModule.7z; retained the initial version."

    maximum = max(parse_version(record.module_version) for record in history)
    current_parts = parse_version(current)
    if current_parts > maximum:
        return current, False, "The committed ModuleVersion is above every historical Release, Beta, Preview, and Draft."

    same_version = [record for record in history if parse_version(record.module_version) == current_parts]
    conflicting_same_version = any(record.fingerprint != fingerprint for record in same_version)
    if current_parts == maximum and same_version and not conflicting_same_version:
        return current, False, "The same ModuleVersion and SmartBP inputs already exist in release history; this is an idempotent rerun."

    latest = max(history, key=lambda record: parse_version(record.module_version))
    inputs_changed = latest.fingerprint != fingerprint
    below_history = current_parts < maximum
    if inputs_changed or conflicting_same_version or below_history:
        new_version = next_version(today, [record.module_version for record in history])
        reason = "SmartBP release inputs changed" if inputs_changed else "ModuleVersion is below or conflicts with release history"
        return new_version, True, reason

    return current, False, "SmartBP release inputs match the highest historical module version."


def read_current_version() -> str:
    path = ROOT / TEMPLATE_PATH
    try:
        version = read_component_version(path.read_text(encoding="utf-8"), is_template=True, source=str(path))
        parse_version(version)
        return version
    except (ComponentManifestError, UnicodeDecodeError, ValueError) as error:
        raise RuntimeError(f"Could not read ModuleVersion from {path}: {error}") from error


def write_version(version: str) -> None:
    parse_version(version)
    path = ROOT / TEMPLATE_PATH
    content = path.read_text(encoding="utf-8")
    # Validate the old value before changing the only permitted field.
    read_component_version(content, is_template=True, source=str(path))
    try:
        updated = replace_top_level_string_field(content, "ModuleVersion", version)
    except ComponentManifestError as error:
        raise RuntimeError(f"Could not update ModuleVersion in {path}: {error}") from error
    path.write_text(updated, encoding="utf-8", newline="")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repository", required=True)
    parser.add_argument("--target-commit", required=True)
    parser.add_argument("--target-branch", required=True)
    parser.add_argument("--channel", required=True, choices=("release", "beta", "preview"))
    parser.add_argument("--github-token", default=os.environ.get("GITHUB_TOKEN", ""))
    parser.add_argument("--output-file", default=os.environ.get("GITHUB_OUTPUT", ""))
    args = parser.parse_args()

    if args.target_branch not in {"main", "dev"}:
        raise RuntimeError(f"Unsupported release target branch '{args.target_branch}'. Only main and dev are supported.")
    if not re.fullmatch(r"[0-9a-fA-F]{40}", args.target_commit):
        raise RuntimeError("Release preparation requires a full source commit SHA.")
    if not args.github_token:
        raise RuntimeError("GITHUB_TOKEN is required to include private drafts in release history safely.")
    releases = get_history(args.repository, args.github_token)
    current_version = read_current_version()
    target_fingerprint = get_fingerprint(args.target_commit)
    shanghai_today = dt.datetime.now(dt.timezone(dt.timedelta(hours=8))).date()
    final_version, needs_bump, reason = decide_version(current_version, target_fingerprint, releases, shanghai_today)
    if needs_bump:
        write_version(final_version)

    latest = max(releases, key=lambda record: parse_version(record.module_version), default=None)
    result = {
        "needs_bump": str(needs_bump).lower(),
        "source_sha": args.target_commit.lower(),
        "target_branch": args.target_branch,
        "channel": args.channel,
        "previous_version": current_version,
        "module_version": final_version,
        "baseline_tag": latest.tag if latest else "none",
        "baseline_version": latest.module_version if latest else "none",
        "target_fingerprint": target_fingerprint,
        "reason": reason,
    }
    output = "".join(f"{key}={value}\n" for key, value in result.items())
    if args.output_file:
        with open(args.output_file, "a", encoding="utf-8", newline="") as file:
            file.write(output)
    print(json.dumps(result, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        print(f"SmartBP release preparation blocked: {error}", file=sys.stderr)
        raise SystemExit(1)
