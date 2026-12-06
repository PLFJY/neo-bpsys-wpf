import datetime as dt
import unittest

from tools.prepare_release import ReleaseRecord, decide_version, next_version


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


if __name__ == "__main__":
    unittest.main()
