import datetime as dt
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib.error import HTTPError

from tools.prepare_release import ReleaseRecord, actual_commit, decide_version, next_version, read_current_version, read_version_at, write_version
from tools.smartbp_component import ComponentManifestError, read_component_version, replace_top_level_string_field

REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
REAL_TEMPLATE_COMMIT = "c41c644e7b520461e4b964413eab440bfa5f33c4"


def release(version: str, fingerprint: str, *, draft: bool = False, channel: str = "Release") -> ReleaseRecord:
    return ReleaseRecord(
        tag=f"v{version}+0123456",
        commit="0123456789abcdef0123456789abcdef01234567",
        module_version=version,
        fingerprint=fingerprint,
        is_draft=draft,
        channel=channel,
    )


class ModuleVersionPolicyTests(unittest.TestCase):
    def setUp(self) -> None:
        self.today = dt.date(2026, 12, 6)

    def test_unchanged_inputs_are_idempotent(self) -> None:
        version, bump, _ = decide_version("26.12.6", "same", [release("26.12.6", "same")], self.today)
        self.assertEqual("26.12.6", version)
        self.assertFalse(bump)

    def test_module_change_increments_current_date(self) -> None:
        version, bump, _ = decide_version("26.12.6", "new", [release("26.12.6", "old")], self.today)
        self.assertEqual("26.12.6.1", version)
        self.assertTrue(bump)

    def test_manual_higher_version_is_preserved(self) -> None:
        version, bump, _ = decide_version("26.12.7", "new", [release("26.12.6", "old")], self.today)
        self.assertEqual("26.12.7", version)
        self.assertFalse(bump)

    def test_cross_channel_versions_share_the_same_history(self) -> None:
        history = [release("26.12.6", "same"), release("26.12.6.1", "next", channel="Beta")]
        version, bump, _ = decide_version("26.12.6", "same", history, self.today)
        self.assertEqual("26.12.6.2", version)
        self.assertTrue(bump)

    def test_same_version_with_different_inputs_is_repaired(self) -> None:
        history = [release("26.12.6", "old"), release("26.12.6", "different", channel="Preview")]
        version, bump, _ = decide_version("26.12.6", "current", history, self.today)
        self.assertEqual("26.12.6.1", version)
        self.assertTrue(bump)

    def test_same_draft_rerun_does_not_increment_again(self) -> None:
        history = [release("26.12.6.1", "same", draft=True, channel="Beta")]
        version, bump, _ = decide_version("26.12.6.1", "same", history, self.today)
        self.assertEqual("26.12.6.1", version)
        self.assertFalse(bump)

    def test_future_history_increments_the_future_date(self) -> None:
        self.assertEqual("27.1.3.1", next_version(self.today, ["27.1.3"]))

    def test_version_only_unchanged_input_does_not_trigger_bump(self) -> None:
        version, bump, _ = decide_version("26.12.6.1", "same", [release("26.12.6", "same")], self.today)
        self.assertEqual("26.12.6.1", version)
        self.assertFalse(bump)

    def test_current_and_historical_real_templates_are_readable(self) -> None:
        current_version = read_current_version()
        self.assertEqual(current_version, read_version_at("HEAD"))
        self.assertEqual(current_version, read_version_at(REAL_TEMPLATE_COMMIT))

    def test_version_rewrite_preserves_the_abi_placeholder_and_other_fields(self) -> None:
        path = REPOSITORY_ROOT / "neo-bpsys-wpf.SmartBp.Module" / "component.json.template"
        before = path.read_text(encoding="utf-8")
        updated = replace_top_level_string_field(before, "ModuleVersion", "26.12.6.1")
        self.assertEqual(before.replace('"ModuleVersion": "26.10.21"', '"ModuleVersion": "26.12.6.1"'), updated)
        self.assertIn('"RuntimeAbiVersion": @@SmartBpRuntimeAbiVersion@@', updated)
        self.assertEqual("26.12.6.1", read_component_version(updated, is_template=True))

    def test_template_reader_rejects_missing_duplicate_and_malformed_versions(self) -> None:
        valid = '{"ComponentId":"SmartBpModule","ModuleVersion":"26.10.21","RuntimeAbiVersion":@@SmartBpRuntimeAbiVersion@@}'
        with self.assertRaises(ComponentManifestError):
            read_component_version(valid.replace('"ModuleVersion":"26.10.21",', ''), is_template=True)
        with self.assertRaises(ComponentManifestError):
            read_component_version(valid.replace('"RuntimeAbiVersion":', '"ModuleVersion":"26.10.22","RuntimeAbiVersion":'), is_template=True)
        with self.assertRaises(ComponentManifestError):
            read_component_version(valid.replace('"26.10.21"', '26.10.21'), is_template=True)

    def test_legacy_component_json_is_read_only_when_template_is_absent(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            subprocess.run(["git", "init", "-q"], cwd=root, check=True)
            legacy = root / "neo-bpsys-wpf.SmartBp.Module" / "component.json"
            legacy.parent.mkdir(parents=True)
            legacy.write_text(
                '{"ComponentId":"SmartBpModule","ModuleVersion":"26.10.21","RuntimeAbiVersion":7}',
                encoding="utf-8",
            )
            subprocess.run(["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "add", "."], cwd=root, check=True)
            subprocess.run(["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-qm", "legacy manifest"], cwd=root, check=True)
            commit = subprocess.run(["git", "rev-parse", "HEAD"], cwd=root, check=True, text=True, capture_output=True).stdout.strip()
            from tools.smartbp_component import read_version_at as read_version_from_repository

            self.assertEqual("26.10.21", read_version_from_repository(root, commit))

    def test_release_tag_api_resolves_annotated_tag_commit(self) -> None:
        tag_object = "abcdef0123456789abcdef0123456789abcdef01"
        commit = "0123456789abcdef0123456789abcdef01234567"
        responses = [
            {"object": {"type": "tag", "sha": tag_object}},
            {"object": {"type": "commit", "sha": commit}},
        ]
        with patch("tools.prepare_release.git", return_value=""), patch(
            "tools.prepare_release.api_json", side_effect=responses
        ):
            self.assertEqual(commit, actual_commit({"tag_name": "v3.2.6+test", "target_commitish": "dev"}, "token", "PLFJY/neo-bpsys-wpf"))

    def test_release_branch_name_is_never_used_as_a_commit_fallback(self) -> None:
        url = "https://api.github.com/repos/PLFJY/neo-bpsys-wpf/git/ref/tags/v3.2.6%2Btest"
        not_found = HTTPError(url, 404, "Not Found", None, None)
        with patch("tools.prepare_release.git", return_value=""), patch(
            "tools.prepare_release.api_json", side_effect=not_found
        ):
            with self.assertRaisesRegex(RuntimeError, "actual tag commit cannot be resolved"):
                actual_commit({"tag_name": "v3.2.6+test", "target_commitish": "dev"}, "token", "PLFJY/neo-bpsys-wpf")


if __name__ == "__main__":
    unittest.main()
