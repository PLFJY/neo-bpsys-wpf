import datetime as dt
import unittest
from unittest.mock import patch
from urllib.error import HTTPError, URLError

from tools.prepare_release import ReleaseRecord, actual_commit, decide_version, get_history, next_version


class ModuleVersionPolicyTests(unittest.TestCase):
    """Protect release version uniqueness and fail-closed history access."""

    def test_versions_share_history_and_preserve_unchanged_baseline(self):
        today = dt.date(2026, 12, 6)
        history = [ReleaseRecord("preview", "26.12.6.2", {}), ReleaseRecord("release", "26.12.6", {})]
        self.assertEqual("26.12.6.2", decide_version(history, False, today))
        self.assertEqual("26.12.6.3", decide_version(history, True, today))
        self.assertEqual("26.12.6", decide_version([], False, today))
        self.assertEqual("26.12.7", next_version(dt.date(2026, 12, 7), [r.module_version for r in history]))

    def test_complete_drafts_and_prereleases_use_asset_versions(self):
        releases = [
            {"id": 1, "tag_name": "release", "assets": [{"name": "SmartBpModule.7z"}]},
            {"id": 2, "tag_name": "beta", "prerelease": True},
            {"id": 3, "tag_name": "draft", "draft": True},
        ]
        for release in releases[1:]:
            release["assets"] = [{"name": "SmartBpModule.7z"}, {"name": "SmartBpModuleManifest.json", "url": "asset"}]
        with patch("tools.prepare_release.release_pages", return_value=releases), patch(
            "tools.prepare_release.api_json", side_effect=[
                {"ComponentId": "SmartBpModule", "ModuleVersion": "26.12.6.1"},
                {"ComponentId": "SmartBpModule", "ModuleVersion": "26.12.6"},
            ]
        ):
            history = get_history("owner/repo", "token")
        self.assertEqual(["draft", "beta"], [r.tag for r in history])
        self.assertEqual(["26.12.6.1", "26.12.6"], [r.module_version for r in history])
        for error in (URLError("offline"), HTTPError("asset", 503, "Unavailable", None, None)):
            with self.subTest(error=error), patch("tools.prepare_release.release_pages", return_value=releases), patch(
                "tools.prepare_release.api_json", side_effect=error
            ), self.assertRaises(type(error)):
                get_history("owner/repo", "token")
        with patch("tools.prepare_release.release_pages", side_effect=URLError("offline")), self.assertRaises(URLError):
            get_history("owner/repo", "token")

    def test_tag_peeling_and_uncreated_draft_tag(self):
        sha = "a" * 40
        release = {"tag_name": "v1", "target_commitish": sha, "draft": True}
        with patch("tools.prepare_release.api_json", side_effect=[
            {"object": {"type": "tag", "sha": "b" * 40}},
            {"object": {"type": "commit", "sha": sha}},
        ]):
            self.assertEqual(sha, actual_commit(release, "token", "owner/repo"))
        for status in (404, 503):
            with patch("tools.prepare_release.api_json", side_effect=HTTPError("tag", status, "error", None, None)):
                if status == 404:
                    self.assertEqual(sha, actual_commit(release, "token", "owner/repo"))
                    with self.assertRaises(HTTPError):
                        actual_commit({**release, "draft": False}, "token", "owner/repo")
                    with self.assertRaises(HTTPError):
                        actual_commit({**release, "target_commitish": "dev"}, "token", "owner/repo")
                else:
                    with self.assertRaises(HTTPError):
                        actual_commit(release, "token", "owner/repo")


if __name__ == "__main__":
    unittest.main()
