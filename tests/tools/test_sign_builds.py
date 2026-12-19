import shutil
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "tools"))
import sign_builds  # noqa: E402


class SignBuildsTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("openssl"), "needs openssl")
    def test_the_signed_list_is_builds_json_signed_with_the_release_key(self):
        sign_builds.check()

    def test_a_build_needs_its_hashes_system_and_user_data_folder(self):
        good = {"name": "FM27 27.1.0 (Steam)", "os": "windows", "game_assembly": "a" * 64, "game_plugin": "b" * 64,
                "user_data": "Football Manager 27"}
        sign_builds.check_build(good)
        for field, value in (("os", "linux"), ("game_assembly", "A" * 64), ("game_plugin", "b" * 63),
                             ("user_data", "Football Manager 2024"), ("name", " ")):
            with self.subTest(field=field), self.assertRaises(SystemExit):
                sign_builds.check_build({**good, field: value})

    def test_min_plugin_is_a_release_number(self):
        good = {"name": "FM27 27.2.0 (Steam)", "os": "windows", "game_assembly": "a" * 64, "game_plugin": "b" * 64,
                "user_data": "Football Manager 27", "min_plugin": "1.0.9"}
        sign_builds.check_build(good)
        for value in ("1.0", "v1.0.9", "1.0.9-rc1", None):
            with self.subTest(value=value), self.assertRaises(SystemExit):
                sign_builds.check_build({**good, "min_plugin": value})

    # 1.0.9 and earlier read the first form: it leaves out the builds they
    # don't work on, and min_plugin, which they don't know.
    def test_the_first_form_has_the_builds_up_to_1_0_9_work_on(self):
        build = {"name": "x", "os": "windows", "game_assembly": "a" * 64, "game_plugin": "b" * 64,
                 "user_data": "Football Manager 27"}
        listing = {"format": 2, "issued": "2026-12-09T00:00:00Z", "builds": [
            {**build, "name": "any"}, {**build, "name": "1.0.9", "min_plugin": "1.0.9"},
            {**build, "name": "1.0.10", "min_plugin": "1.0.10"}, {**build, "name": "1.1.0", "min_plugin": "1.1.0"}]}
        legacy = sign_builds.legacy_listing(listing)
        self.assertEqual(list(legacy), ["issued", "builds"])
        self.assertEqual(legacy["issued"], listing["issued"])
        self.assertEqual([item["name"] for item in legacy["builds"]], ["any", "1.0.9"])
        self.assertTrue(all("min_plugin" not in item for item in legacy["builds"]))

    def test_a_game_folder_is_read(self):
        import tempfile
        with tempfile.TemporaryDirectory() as name:
            folder = Path(name)
            (folder / "fm_Data" / "Plugins" / "x86_64").mkdir(parents=True)
            (folder / "GameAssembly.dll").write_bytes(b"assembly")
            (folder / "fm_Data" / "Plugins" / "x86_64" / "game_plugin.dll").write_bytes(b"plugin")
            (folder / "fm_Data" / "app.info").write_text("Sports Interactive\nFootball Manager 27", encoding="utf-8")
            build = sign_builds.game_folder(folder)
            self.assertEqual(build["os"], "windows")
            self.assertEqual(build["user_data"], "Football Manager 27")
            self.assertEqual(build["game_assembly"], sign_builds.file_hash(folder / "GameAssembly.dll"))
            sign_builds.check_build({"name": "x", **build})


if __name__ == "__main__":
    unittest.main()
