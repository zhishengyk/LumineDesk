"""Offline visual index tests. Only NumPy is needed, no GPU or model weights."""
import hashlib
import os
from pathlib import Path
import sys
import tempfile
import unittest

try:
    import numpy as np
except ImportError:
    np = None
if "spatial_memory" not in sys.modules:
    sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LumineDesk.Infrastructure" / "Advisor"))
import spatial_memory as sm


@unittest.skipUnless(np is not None and hasattr(os, "getuid"), "Linux and NumPy required")
class SpatialTests(unittest.TestCase):
    """Keep raw imagery, trusted run membership and route order distinct."""

    def setUp(self):
        sm.np = np
        self.old, self.now = "a" * 32, "b" * 32
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.gallery = sm.Gallery(self.root)
        self.vector = np.zeros(8448, np.float32)
        self.vector[0] = 1.

    def query(self, run, frame, runs=(), similarity=1.):
        vec = self.vector.copy()
        vec[:2] = (similarity, (1 - similarity ** 2) ** .5)
        sha = hashlib.sha256(f"{run}_{frame}".encode()).hexdigest()
        return self.gallery.query(dict(run=run, frameId=frame, sha=sha, runs=runs), vec)

    def test_blank_transition_with_small_overlay(self):
        try:
            import cv2
        except ImportError:
            self.skipTest("requires OpenCV")
        image = np.zeros((322, 322, 3), np.uint8)
        image[-4:, -100:, :] = 255
        self.assertFalse(sm.has_detail(image))
        image[:160, :, :] = 50
        self.assertTrue(sm.has_detail(image))

    def test_scoped_reload(self):
        self.query(self.old, 45)
        self.assertEqual(self.gallery.file(self.old).stat().st_mode & 0o777, 0o600)
        self.gallery = sm.Gallery(self.root)
        self.assertEqual(self.query(self.now, 10)["status"], "no_match")
        result = self.query(self.now, 20, [self.old])
        self.assertEqual((result["run"], result["frameId"]), (self.old, 45))
        self.assertEqual(self.query(self.now, 30)["status"], "no_match")
        self.assertNotIn(self.old, self.gallery.runs)

    def test_only_prior_nonadjacent_frames_are_eligible(self):
        self.query(self.now, 140)
        for frame in (1, 140, 239):
            self.assertEqual(self.query(self.now, frame)["indexed"], 0)
        self.assertEqual(self.query(self.now, 240)["frameId"], 140)

    def test_short_history_can_support_an_ambiguous_view(self):
        self.query(self.old, 30)
        self.assertEqual(self.query(self.now, 1, [self.old], .43)["status"], "no_match")
        self.query(self.now, 5, [self.old])
        match = self.query(self.now, 8, [self.old], .43)
        self.assertEqual((match["score"], match["orderBonus"]), (.43, .12))
        self.assertEqual(self.query(self.now, 11, [self.old], 0.)["status"], "no_match")
        self.assertEqual(self.query(self.now, 13, [self.old], .43)["status"], "no_match")

    def test_declines_foreign_paths_and_recovers_on_retry(self):
        with self.assertRaises(ValueError):
            self.gallery.file("../untrusted")
        self.query(self.old, 15)
        path = self.gallery.file(self.old)
        self.gallery = sm.Gallery(self.root)
        path.chmod(0o644)
        with self.assertRaises(ValueError):
            self.query(self.now, 130, [self.old])
        path.chmod(0o600)
        self.assertEqual(self.query(self.now, 130, [self.old])["frameId"], 15)

    def test_chunk_growth_and_frame_replay(self):
        for i in range(1, 141):
            self.query(self.old, i)
        self.query(self.old, 140)
        self.gallery = sm.Gallery(self.root)
        self.assertEqual(self.query(self.now, 1, [self.old])["indexed"], 140)


if __name__ == "__main__":
    unittest.main()
