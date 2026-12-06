#!/usr/bin/env python3
"""Determine a build-time SmartBP version from released manifests and Git diff."""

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

ROOT = Path(__file__).resolve().parents[1]
# Keep the input boundary explicit: module assets, consumed shared contracts and
# build inputs. Do not inspect historical scripts or fingerprint old source trees.
INPUT_PATHS = (
    "neo-bpsys-wpf.SmartBp.Module/", "neo-bpsys-wpf.ProductTour/",
    "neo-bpsys-wpf.Core/AppConstants.cs", "neo-bpsys-wpf.Core/IAppHost.cs",
    "neo-bpsys-wpf.Core/Abstractions/ViewModelBase.cs",
    "neo-bpsys-wpf.Core/Abstractions/ObservableObjectBase.cs",
    "neo-bpsys-wpf.Core/Abstractions/Services/ISmartBp*.cs",
    "neo-bpsys-wpf.Core/Abstractions/Services/IPaddle*.cs",
    "neo-bpsys-wpf.Core/Abstractions/Services/IOcr*.cs",
    *(f"neo-bpsys-wpf.Core/Abstractions/Services/{name}.cs" for name in (
        "ICharacterSelectionService", "ICharacterTransitionQueue", "ICudaDeviceDetector",
        "IFileDownloadService", "IFilePickerService", "IGameGuidanceService",
        "IGitHubDownloadUrlResolver", "IGlobalRestartService", "IInfoBarService",
        "ISettingsHostService", "ISharedDataService", "IWindowCaptureService",
    )),
    ":(glob)neo-bpsys-wpf.Core/Models/*.cs",  # Shared game/settings/region models.
    "neo-bpsys-wpf.Core/Models/SmartBpModule/", "neo-bpsys-wpf.Core/Models/ScoreSystem/",
    *(f"neo-bpsys-wpf.Core/Enums/{name}.cs" for name in (
        "BanListName", "Camp", "CaptureMethod", "GameAction", "GameProgress",
        "GameResult", "Map", "TeamType", "TraitType",
    )),
    "neo-bpsys-wpf.Core/Events/GameGuidance*.cs", "neo-bpsys-wpf.Core/Events/Character*.cs",
    "neo-bpsys-wpf.Core/Helpers/MessageBoxHelper.cs",
    "neo-bpsys-wpf.Core/neo-bpsys-wpf.Core.csproj",
    "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
    "SmartBpModuleAssemblyOwnership.json",
    "neo-bpsys-wpf/Resources/SmartBpManagedAssets.json", "build.ps1",
    ":(exclude,glob)**/*.md",
)



@dataclass(frozen=True)
class ReleaseRecord:
    tag: str
    module_version: str
    release: dict[str, Any]


def git(*args: str) -> str:
    result = subprocess.run(["git", *args], cwd=ROOT, text=True, capture_output=True)
    if result.returncode:
        raise RuntimeError(f"git {' '.join(args)} failed: {result.stderr.strip()}")
    return result.stdout.strip()


def parse_version(value: str) -> tuple[int, int, int, int]:
    if not isinstance(value, str) or not re.fullmatch(r"[0-9]{2}\.[0-9]{1,2}\.[0-9]{1,2}(?:\.[0-9]+)?", value):
        raise ValueError(f"Invalid released ModuleVersion: {value!r}")
    parts = [int(part) for part in value.split(".")]
    dt.date(2000 + parts[0], parts[1], parts[2])
    if len(parts) == 4 and not 1 <= parts[3] <= 2147483647:
        raise ValueError(f"Invalid ModuleVersion revision: {value!r}")
    return tuple(parts + ([0] if len(parts) == 3 else []))


def next_version(today: dt.date, historical: list[str]) -> str:
    day = (today.year % 100, today.month, today.day)
    revisions = [parse_version(value)[3] for value in historical if parse_version(value)[:3] == day]
    base = f"{day[0]:02d}.{day[1]}.{day[2]}"
    return f"{base}.{max(revisions) + 1}" if revisions else base


def api_json(url: str, token: str, *, asset: bool = False) -> Any:
    headers = {
        "Accept": "application/octet-stream" if asset else "application/vnd.github+json",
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
    tag = str(release["tag_name"])
    try:
        reference = api_json(
            f"https://api.github.com/repos/{repository}/git/ref/tags/{urllib.parse.quote(tag, safe='')}", token
        )
    except urllib.error.HTTPError as error:
        # GitHub does not create a new tag until its Draft is published. Our drafts
        # carry an immutable full SHA; never resolve a moving target branch here.
        target = str(release.get("target_commitish", ""))
        if error.code == 404 and release.get("draft") and re.fullmatch(r"[0-9a-fA-F]{40}", target):
            return target.lower()
        raise
    for _ in range(8):
        obj = reference.get("object", {})
        sha = str(obj.get("sha", ""))
        if not re.fullmatch(r"[0-9a-fA-F]{40}", sha):
            break
        if obj.get("type") == "commit":
            return sha.lower()
        if obj.get("type") != "tag":
            break
        reference = api_json(f"https://api.github.com/repos/{repository}/git/tags/{sha}", token)
    raise RuntimeError(f"Cannot resolve actual tag commit for Release '{tag}'.")


def get_history(repository: str, token: str) -> list[ReleaseRecord]:
    history = []
    releases = sorted(release_pages(repository, token), key=lambda r: r["id"], reverse=True)
    for release in releases:
        assets = {asset["name"]: asset for asset in release.get("assets", [])}
        if not {"SmartBpModule.7z", "SmartBpModuleManifest.json"} <= assets.keys():
            continue
        manifest = api_json(assets["SmartBpModuleManifest.json"]["url"], token, asset=True)
        if not isinstance(manifest, dict) or manifest.get("ComponentId") != "SmartBpModule":
            raise ValueError(f"Invalid SmartBP manifest in Release '{release['tag_name']}'.")
        version = manifest.get("ModuleVersion")
        parse_version(version)
        history.append(ReleaseRecord(release["tag_name"], version, release))
    return history


def changed_inputs(baseline: str, target: str) -> list[str]:
    # Compare the two trees, including additions, deletions and renamed inputs.
    return git("diff", "--name-only", "--no-renames", baseline, target, "--", *INPUT_PATHS).splitlines()


def decide_version(history: list[ReleaseRecord], changed: bool, today: dt.date) -> str:
    if history and not changed:
        return history[0].module_version
    return next_version(today, [record.module_version for record in history])


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repository", required=True)
    parser.add_argument("--target-commit", required=True)
    parser.add_argument("--github-token", default=os.environ.get("GITHUB_TOKEN", ""))
    parser.add_argument("--output-file", default=os.environ.get("GITHUB_OUTPUT", ""))
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-fA-F]{40}", args.target_commit):
        raise ValueError("A full source commit SHA is required.")
    if not args.github_token:
        raise RuntimeError("GITHUB_TOKEN is required to include Draft Releases.")
    git("cat-file", "-e", f"{args.target_commit}^{{commit}}")
    history = get_history(args.repository, args.github_token)
    baseline = history[0] if history else None
    baseline_commit = actual_commit(baseline.release, args.github_token, args.repository) if baseline else ""
    changed = changed_inputs(baseline_commit, args.target_commit) if baseline else []
    today = dt.datetime.now(dt.timezone(dt.timedelta(hours=8))).date()
    result = {
        "source_sha": args.target_commit.lower(),
        "module_version": decide_version(history, bool(changed), today),
        "baseline_tag": baseline.tag if baseline else "none",
        "baseline_commit": baseline_commit or "none",
        "previous_version": baseline.module_version if baseline else "none",
    }
    if args.output_file:
        with open(args.output_file, "a", encoding="utf-8", newline="") as file:
            file.write("".join(f"{key}={value}\n" for key, value in result.items()))
    print(json.dumps({**result, "changed_inputs": changed}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        print(f"SmartBP release preparation blocked: {error}", file=sys.stderr)
        raise SystemExit(1)
