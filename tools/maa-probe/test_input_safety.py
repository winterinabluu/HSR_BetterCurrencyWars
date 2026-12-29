import unittest
from unittest.mock import Mock, patch

from PIL import Image, ImageDraw

from live_smoke import CARD_POINTS, PageTimeout, Run, STEPS, selected_card, term_key, wait_mouse_idle
from page_reader import PageReader, centered_panel_y


def selection(indices, scale=1):
    image = Image.new("RGB", (1600, 900))
    image.info["center_y_scale"] = scale
    for i in indices:
        x = CARD_POINTS[i][0]
        ImageDraw.Draw(image).rectangle((x - 196, centered_panel_y(image, 164),
                                         x + 196, centered_panel_y(image, 724)), outline="white", width=5)
    return image


class InputSafetyTests(unittest.TestCase):
    def setUp(self):
        self.run = run = Run.__new__(Run)
        run.event = Mock()
        run.check_stop = Mock()
        run.save_page_frame = Mock()
        run.controller = Mock()
        run.round, run.input_count, run.completed_rounds = 1, 0, 0
        run.hwnd, run.pid = 1, 2
        run.require_foreground = False
        self.window = {"origin": (0, 0), "size": (1600, 900)}
        run.window_geometry = self.window
        self.geometry = {**self.window, "content": (0, 1600, 900)}
        run.wait_for_mouse_idle = Mock(return_value=(30, 30))
        self.enterContext(patch("live_smoke.probe.client_geometry", return_value=self.window))
        self.enterContext(patch("live_smoke.KEY_STATE", return_value=0))
        self.enterContext(patch("live_smoke.time.sleep"))

    def test_difficulty_button_alone_does_not_allow_start(self):
        button = {"text": "开始对局", "y": .7}
        reader = PageReader(Mock(side_effect=[[button], [{"text": "入画奇航", "y": .2}, button]]),
                            term_key, Mock())
        self.assertFalse(reader.matches(selection([]), "difficulty"))
        self.assertTrue(reader.matches(selection([]), "difficulty"))

    def test_card_border_for_each_slot_and_aspect(self):
        for scale in (1, .9):
            for index in range(3):
                self.assertEqual(selected_card(selection([index], scale)), index)
            for indices in ([], [0, 1], [0, 2, 1]):
                self.assertIsNone(selected_card(selection(indices, scale)))

    def test_confirm_requires_the_original_slot_and_card_names(self):
        run = self.run
        for indices, same_names, expected in (([2], True, False), ([0], False, False), ([0], True, True)):
            run.advance = Mock()
            run.observe = Mock(return_value=("board", None, {}))
            run.settle = Mock()
            run.confirm_investment(0, Mock(), verify_selected=lambda frame: same_names)
            verify = run.advance.call_args.kwargs["verify"]
            self.assertEqual(verify(selection(indices)), expected)

    def test_mouse_move_discards_observation_and_runs_verifier_again(self):
        frames = [selection([]), selection([1])]
        self.run.observe = Mock(side_effect=[("home", f, self.geometry) for f in frames])
        verify = Mock(side_effect=[True, False])
        with patch("live_smoke.cursor_position", return_value=(40, 30)):
            with self.assertRaisesRegex(RuntimeError, "页面内容发生变化"):
                self.run.advance(*STEPS[0], verify=verify)
        self.assertEqual(self.run.wait_for_mouse_idle.call_count, 2)
        self.assertEqual([c.args[0] for c in verify.call_args_list], frames)
        self.run.controller.post_click.assert_not_called()

    def test_lost_cursor_and_expired_verification_cannot_click(self):
        for position, reason in ((None, "光标"), ((30, 30), "过期")):
            self.run.observe = Mock(return_value=("home", selection([]), self.geometry))
            self.run.frame_deadline = 0
            with patch("live_smoke.cursor_position", return_value=position):
                with self.assertRaisesRegex(RuntimeError, reason):
                    self.run.advance(*STEPS[0])
            self.run.controller.post_click.assert_not_called()
        with self.assertRaisesRegex(RuntimeError, "光标"):
            wait_mouse_idle(.8, 30, check_stop=Mock(), cursor_fn=lambda: None)

    def test_timeout_after_ocr_cannot_confirm_and_filenames_are_distinct(self):
        self.run.live_frame = Mock(return_value=(selection([]), self.geometry))
        self.run.matches = Mock(return_value=True)
        for n in (1, 2):
            self.run.round = n
            with patch("live_smoke.time.monotonic", side_effect=[0, 0, 1, 1.25, 1.25, 15.75]):
                with self.assertRaises(PageTimeout):
                    self.run.observe(("home",), 5)
        saved = [c.args[1] for c in self.run.save_page_frame.call_args_list]
        self.assertEqual(len(set(saved)), 2)
        self.assertEqual(saved, [c.kwargs["file"] for c in self.run.event.call_args_list])

    def test_moving_window_between_frames_aborts_before_capture(self):
        self.run.window_geometry = {**self.window, "origin": (20, 30)}
        with self.assertRaisesRegex(RuntimeError, "位置"):
            self.run.live_frame()
        self.run.controller.post_screencap.assert_not_called()
