import tempfile
import unittest
from pathlib import Path

import prune_generated as pg

OPT = "Assets/VRUnityGenerated/Optimized"


class PlanTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = Path(self.tmp.name)
        (self.project / OPT).mkdir(parents=True)

    def tearDown(self):
        self.tmp.cleanup()

    def scene(self, name, slot="", body=""):
        path = self.project / OPT / f"{name}.unity"
        path.write_text(f"  blueprintId: {slot}\n{body}")
        return path

    def asset_folder(self, name, guid):
        folder = self.project / OPT / name
        folder.mkdir()
        (folder / "Mask.asset").write_text("mask")
        (folder / "Mask.asset.meta").write_text(f"fileFormatVersion: 2\nguid: {guid}\n")

    def plan(self):
        archive, keep = pg.plan(self.project)
        return {str(p).split("/")[-1] for p, _ in archive}, {str(p).split("/")[-1] for p, _ in keep}

    def test_rules(self):
        self.scene("Robot-Poor")                                    # stable variant, no slot yet
        self.scene("Robot-Poor-20261027", slot="avtr_old")          # holds a slot the stable one lacks
        self.scene("Robot-Poor-20261101")                           # superseded, no slot
        self.scene("Cat-Poor-20261101")                           # newest of its group: kept
        self.asset_folder("Robot-Poor-20261020", "a" * 32)          # orphaned, unreferenced
        self.asset_folder("Robot-Poor-20261021", "b" * 32)          # orphaned, still used below
        self.scene("Other", body="guid: " + "b" * 32)
        archive, keep = self.plan()
        self.assertEqual(archive, {"Robot-Poor-20261101.unity", "Robot-Poor-20261020"})
        self.assertTrue({"Robot-Poor-20261027.unity", "Cat-Poor-20261101.unity", "Robot-Poor-20261021"} <= keep)

    def test_slot_already_moved_to_stable_variant(self):
        self.scene("Robot-Poor", slot="avtr_same")
        self.scene("Robot-Poor-20261027", slot="avtr_same")
        archive, _ = self.plan()
        self.assertEqual(archive, {"Robot-Poor-20261027.unity"})


if __name__ == "__main__":
    unittest.main()
