import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import Mock, patch

from PIL import Image

from live_smoke import Run, StopRequested


class PerformanceTests(unittest.TestCase):
    def setUp(self):
        self.run = Run.__new__(Run)
        self.run.worker = Mock()
        self.run.event = Mock()
        self.run.check_stop = Mock()
        self.run.live_frame = Mock(return_value=(Image.new("RGB", (1600, 900)), {}))
        self.run.matches = Mock(return_value=True)
        self.clock = 0
        self.enterContext(patch("live_smoke.time.monotonic", lambda: self.clock))
        self.enterContext(patch("live_smoke.time.sleep", self.advance))

    def advance(self, seconds):
        self.clock += seconds

    def test_wait_shortens_only_after_three_stable_observations(self):
        self.run.matches.side_effect = [True, True, False, True, True, True]
        self.run.settle(8, "modifiers")
        self.assertEqual(self.clock, 5.25)
        self.run.event.assert_called_once_with("settled", page="modifiers", limit=8, seconds=5.25)

    def test_unconfirmed_or_changing_board_keeps_original_wait(self):
        self.run.matches.return_value = False
        self.run.settle(3, "board")
        self.assertEqual(self.clock, 3)
        self.run.matches.return_value = True
        with patch("live_smoke.difference", return_value=10):
            self.run.settle(3, "board")
        self.assertEqual(self.clock, 6)
        self.run.event.assert_not_called()

    def test_stopping_during_wait_propagates(self):
        self.run.live_frame.side_effect = StopRequested()
        with self.assertRaises(StopRequested):
            self.run.settle(3, "board")

    def test_ocr_crops_do_not_touch_disk(self):
        with TemporaryDirectory() as folder:
            self.run.root = Path(folder)
            image, _ = self.run.live_frame()
            self.run.worker.read.side_effect = [{"lines": []}, {"raw": ["A", "B", "C"], "matched": ["A", "B", "C"]}]
            self.assertEqual(self.run.read_page_labels(image, None, None), [])
            self.assertEqual(self.run.recognize_investments(None, None, image, "frame")["matched"], ["A", "B", "C"])
            self.assertEqual(list(self.run.root.iterdir()), [])
