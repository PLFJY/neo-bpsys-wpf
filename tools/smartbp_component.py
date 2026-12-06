"""Read SmartBP component manifests and templates without rewriting ABI tokens."""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path
from typing import Any

TEMPLATE_PATH = "neo-bpsys-wpf.SmartBp.Module/component.json.template"
LEGACY_PATH = "neo-bpsys-wpf.SmartBp.Module/component.json"
ABI_PLACEHOLDER = "@@SmartBpRuntimeAbiVersion@@"


class ComponentManifestError(ValueError):
    """Raised when a SmartBP component manifest is missing or ambiguous."""


def _reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise ComponentManifestError(f"Duplicate JSON field '{key}'.")
        result[key] = value
    return result


def parse_component_json(content: str, *, is_template: bool = False) -> dict[str, Any]:
    """Parse component JSON, accepting the single unevaluated ABI template token."""
    if is_template:
        pattern = re.compile(r'(?m)("RuntimeAbiVersion"\s*:\s*)@@SmartBpRuntimeAbiVersion@@(?=\s*[,}])')
        content, count = pattern.subn(r"\1null", content)
        if count != 1:
            raise ComponentManifestError(
                "component.json.template must contain exactly one RuntimeAbiVersion ABI placeholder."
            )
    try:
        value = json.loads(content, object_pairs_hook=_reject_duplicate_keys)
    except (json.JSONDecodeError, ComponentManifestError) as error:
        raise ComponentManifestError(f"Invalid SmartBP component JSON: {error}") from error
    if not isinstance(value, dict):
        raise ComponentManifestError("SmartBP component JSON root must be an object.")
    return value


def read_component_version(content: str, *, is_template: bool = False, source: str = "component manifest") -> str:
    """Read the unique, non-empty top-level ModuleVersion field."""
    try:
        component = parse_component_json(content, is_template=is_template)
    except ComponentManifestError as error:
        raise ComponentManifestError(f"{source}: {error}") from error
    version = component.get("ModuleVersion")
    if not isinstance(version, str) or not version.strip():
        raise ComponentManifestError(f"{source}: ModuleVersion must be a non-empty string.")
    return version.strip()


def read_version_at(repository_root: Path, commit: str) -> str:
    """Read a historical template, falling back only when it did not exist to legacy JSON."""
    for relative_path, is_template in ((TEMPLATE_PATH, True), (LEGACY_PATH, False)):
        result = subprocess.run(
            ["git", "show", f"{commit}:{relative_path}"],
            cwd=repository_root,
            capture_output=True,
        )
        if result.returncode != 0:
            continue
        try:
            content = result.stdout.decode("utf-8-sig")
        except UnicodeDecodeError as error:
            raise ComponentManifestError(f"{commit}:{relative_path} is not UTF-8.") from error
        return read_component_version(content, is_template=is_template, source=f"{commit}:{relative_path}")
    raise ComponentManifestError(f"Release commit {commit} has no SmartBP template or legacy component.json.")


def replace_top_level_string_field(content: str, field_name: str, replacement: str) -> str:
    """Replace one top-level JSON string value while preserving every other source byte."""
    parse_component_json(content, is_template=True)
    decoder = json.JSONDecoder()
    index = 0

    def skip_whitespace(position: int) -> int:
        while position < len(content) and content[position] in " \t\r\n":
            position += 1
        return position

    index = skip_whitespace(index)
    if index >= len(content) or content[index] != "{":
        raise ComponentManifestError("SmartBP component template root must be an object.")
    index += 1
    matches: list[tuple[int, int]] = []
    while True:
        index = skip_whitespace(index)
        if index < len(content) and content[index] == "}":
            break
        key_start = index
        key, key_end = decoder.raw_decode(content, index)
        if not isinstance(key, str):
            raise ComponentManifestError("SmartBP component object contains a non-string key.")
        index = skip_whitespace(key_end)
        if index >= len(content) or content[index] != ":":
            raise ComponentManifestError("SmartBP component object is missing a colon.")
        value_start = skip_whitespace(index + 1)
        if content.startswith(ABI_PLACEHOLDER, value_start):
            value, value_end = None, value_start + len(ABI_PLACEHOLDER)
        else:
            value, value_end = decoder.raw_decode(content, value_start)
        if key == field_name:
            if not isinstance(value, str):
                raise ComponentManifestError(f"{field_name} must be a JSON string.")
            matches.append((value_start, value_end))
        index = skip_whitespace(value_end)
        if index < len(content) and content[index] == ",":
            index += 1
            continue
        if index < len(content) and content[index] == "}":
            break
        raise ComponentManifestError("SmartBP component object has an invalid delimiter.")

    if len(matches) != 1:
        raise ComponentManifestError(f"SmartBP component template must contain exactly one top-level {field_name} field.")
    start, end = matches[0]
    return content[:start] + json.dumps(replacement, ensure_ascii=False) + content[end:]
