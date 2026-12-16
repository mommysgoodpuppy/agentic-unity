import tempfile
import unittest
from pathlib import Path

import optimize_avatar as oa


class ProfileTest(unittest.TestCase):
    def test_paths_are_stable_per_source_and_rank(self):
        self.assertEqual(oa.variant_paths("Assets/VRUnityGenerated/Robot.unity", "Poor"),
                         ("Robot-Poor", "Assets/VRUnityGenerated/Optimized/Robot-Poor.unity",
                          "Assets/VRUnityGenerated/Optimized/Robot-Poor.optimize.json"))

    def test_saved_settings_apply_and_given_flags_replace_them(self):
        profile = {"settings": {"cut": ["Body"], "stripSps": True}}
        settings, changed = oa.merge_settings(profile, {})
        self.assertEqual((settings["cut"], settings["stripSps"], settings["decimator"]), (["Body"], True, "stock"))
        self.assertEqual(changed, [])
        settings, changed = oa.merge_settings(profile, {"cut": ["Jacket"], "stripSps": True})
        self.assertEqual(settings["cut"], ["Jacket"])
        self.assertEqual(changed, ["cut"])

    def test_profile_key_tracks_settings_rank_and_helper(self):
        settings, _ = oa.merge_settings({}, {})
        base = oa.profile_key(settings, "Poor", "helper v1")
        self.assertEqual(base, oa.profile_key(dict(settings), "Poor", "helper v1"))
        self.assertNotEqual(base, oa.profile_key({**settings, "cut": ["Body"]}, "Poor", "helper v1"))
        self.assertNotEqual(base, oa.profile_key(settings, "Medium", "helper v1"))
        self.assertNotEqual(base, oa.profile_key(settings, "Poor", "helper v2"))

    def test_hand_edited_variant_is_refused_unless_forced(self):
        with tempfile.TemporaryDirectory() as tmp:
            scene = Path(tmp) / "V.unity"
            self.assertIsNone(oa.check_not_hand_edited(scene, {}, False))  # nothing to overwrite yet
            scene.write_text("generated")
            profile = {"generated": {"variantSha256": oa.file_sha(scene)}}
            self.assertIsNone(oa.check_not_hand_edited(scene, profile, False))
            scene.write_text("generated, then edited by hand")
            self.assertIn("changed since", oa.check_not_hand_edited(scene, profile, False))
            self.assertIsNone(oa.check_not_hand_edited(scene, profile, True))
            self.assertIn("changed since", oa.check_not_hand_edited(scene, {}, False))  # existing but never recorded

    def test_existing_blueprint(self):
        with tempfile.TemporaryDirectory() as tmp:
            scene = Path(tmp) / "V.unity"
            self.assertIsNone(oa.existing_blueprint(scene))
            scene.write_text("  blueprintId: \n")
            self.assertIsNone(oa.existing_blueprint(scene))
            scene.write_text("  blueprintId: avtr_00000000-0000-0000-0000-000000000000\n")
            self.assertEqual(oa.existing_blueprint(scene), "avtr_00000000-0000-0000-0000-000000000000")


if __name__ == "__main__":
    unittest.main()
