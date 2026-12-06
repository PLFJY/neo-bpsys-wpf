#!/usr/bin/env python3
"""Print ModuleVersion from a repository commit's current or legacy manifest."""

from __future__ import annotations

import argparse
from pathlib import Path

try:
    from .smartbp_component import ComponentManifestError, read_version_at
except ImportError:  # Direct execution from the tools directory.
    from smartbp_component import ComponentManifestError, read_version_at


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("commit", help="Git commit to inspect")
    args = parser.parse_args()
    repository_root = Path(__file__).resolve().parents[1]
    try:
        print(read_version_at(repository_root, args.commit))
    except ComponentManifestError as error:
        parser.error(str(error))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
