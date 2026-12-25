import unittest
from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import Mock, patch

import numpy as np
from PIL import Image, ImageDraw

import probe
from live_smoke import (BACKGROUND_CAPTURE_METHOD, BACKGROUND_INPUT_METHOD, CARD_POINTS, EXIT_STEPS,
                        PageTimeout, Run, STEPS, confirmation_window, confirmed_modifiers, main,
                        modifier_slot_crops, modifier_slot_text, term_key, wait_mouse_idle)
from page_reader import PageReader, centered_panel_y


MODIFIERS = ("第一位面强化", "沉重脚步", "同步行动", "首领强化")
CARDS = ["黄金时代", "仙舟梦想", "召唤邀请"]


class OpeningFlowTests(unittest.TestCase):
    def setUp(self):
        self.run = Run.__new__(Run)
        self.run.input_count = 0
        self.run.event = Mock()
        self.run.advance = Mock()
        self.run.settle = Mock()
        self.run.read_modifiers = Mock(return_value=MODIFIERS)
        self.run.read_investments = Mock(return_value={"matched": CARDS})
        self.run.exit_investment = Mock(return_value=True)
        self.names = {name: name for name in MODIFIERS}

    def opening(self, *, required=(), excluded=(), require_all=False, targets=(), rounds=1):
        return self.run.run_openings("ocr", "catalog", self.names, set(required), set(excluded),
                                     require_all, set(targets), rounds, {"蓝海"})

    def test_content_viewport_maps_full_and_letterboxed_frames(self):
        wide = np.full((900, 1600, 3), 32, dtype=np.uint8)
        taller = np.full((1000, 1600, 3), 32, dtype=np.uint8)
        letterboxed = taller.copy()
        letterboxed[:50] = letterboxed[-50:] = 0
        other_ratio = np.full((960, 1600, 3), 32, dtype=np.uint8)
        for frame, viewport, point in [
            (wide, (0, 1600, 900), (1323, 810)),
            (taller, (0, 1600, 1000), (1323, 900)),
            (letterboxed, (50, 1600, 900), (1323, 860)),
        ]:
            self.assertEqual(probe.content_viewport(frame), viewport)
            self.assertEqual(probe.client_point((1323, 810), viewport), point)
        with self.assertRaises(RuntimeError):
            probe.content_viewport(other_ratio)

    def test_centered_panel_scales_around_midpoint(self):
        with Image.new("RGB", (1600, 900)) as frame:
            self.assertEqual(centered_panel_y(frame, 327), 327)
            frame.info["center_y_scale"] = 0.9
            self.assertEqual(centered_panel_y(frame, 327), 339)
            self.assertEqual(centered_panel_y(frame, 620), 603)

    def test_capture_option_keeps_the_expected_input_and_foreground_policy(self):
        for flags, capture, input_method, foreground in (
            ([], probe.CAPTURE_METHOD, probe.INPUT_METHOD, True),
            (["--frame-pool"], BACKGROUND_CAPTURE_METHOD, probe.INPUT_METHOD, True),
            (["--background"], BACKGROUND_CAPTURE_METHOD, BACKGROUND_INPUT_METHOD, False),
        ):
            with self.subTest(flags=flags), TemporaryDirectory() as root:
                args = ["live_smoke.py", "--opening-ocr", "ocr.dll", "--diagnostics-root", root,
                        "--target-modifier", "忍无可忍", *flags]
                with (
                    patch("sys.argv", args),
                    patch("live_smoke.probe.Library.version", return_value=probe.MAA_VERSION),
                    patch("live_smoke.probe.set_dpi_context", return_value=True),
                    patch("live_smoke.probe.star_rail_windows", return_value={1: {"pid": 2}}),
                    patch("live_smoke.probe.activate_game") as activate,
                    patch("live_smoke.Run") as runner,
                    redirect_stdout(StringIO()),
                ):
                    runner.return_value.run_openings.return_value = {"outcome": "matched"}
                    runner.return_value.input_count = runner.return_value.completed_rounds = 0
                    self.assertEqual(main(), 0)
                    self.assertEqual(runner.call_args.args[5], capture)
                    self.assertEqual(runner.call_args.kwargs["input_method"], input_method)
                    self.assertEqual(runner.call_args.kwargs["require_foreground"], foreground)
                    self.assertEqual(activate.called, foreground)

    def test_any_modifier_match_stops_before_next_page(self):
        result = self.opening(required=("同步行动", "战争边疆"))
        self.assertEqual((result["outcome"], result["page"]), ("matched", "modifiers"))
        self.assertEqual(self.run.advance.call_count, 3)
        self.run.exit_investment.assert_not_called()

    def test_all_required_modifiers_match_and_stop_on_modifier_page(self):
        result = self.opening(required=MODIFIERS, require_all=True)

        self.assertEqual((result["outcome"], result["page"]), ("matched", "modifiers"))
        self.assertEqual(self.run.advance.call_count, 3)
        self.run.event.assert_any_call("modifier_result", passed=True, hits=sorted(MODIFIERS),
                                       excluded=[], modifiers=MODIFIERS)
        self.run.exit_investment.assert_not_called()

    def test_all_required_and_exclusions_reject_before_investment_refresh(self):
        for required, excluded, require_all in [
            (("同步行动", "战争边疆"), (), True),
            (("同步行动",), ("沉重脚步",), False),
        ]:
            with self.subTest(required=required, excluded=excluded):
                self.run.exit_investment.reset_mock()
                result = self.opening(required=required, excluded=excluded, require_all=require_all,
                                      targets=("黄金时代",))
                self.assertEqual((result["outcome"], result["page"]), ("miss", "home"))
                self.run.exit_investment.assert_called_once()
                self.assertEqual(self.run.read_investments.call_args.args[2], "round-1-exit")

    def test_refresh_hit_stops_without_selecting_card(self):
        self.run.read_investments.side_effect = [{"matched": CARDS}, {"matched": [*CARDS[:2], "青梅牛马"]}]
        self.run.read_refresh_count = Mock(side_effect=[1, 0])
        result = self.opening(required=("同步行动",), targets=("青梅牛马",), rounds=2)
        self.assertEqual((result["outcome"], result["page"], result["round"]), ("matched", "investment", 1))
        self.assertTrue(result["investment"]["refreshed"])
        self.assertEqual(self.run.advance.call_args.args[:3], ("investment", (560, 820), ("investment",)))
        self.run.exit_investment.assert_not_called()

    def test_misses_return_to_home_until_round_limit(self):
        self.run.read_refresh_count = Mock(side_effect=[1, 0, 1, 0])
        result = self.opening(targets=("青梅牛马",), rounds=2)
        self.assertEqual((result["outcome"], result["page"], result["round"]), ("miss", "home", 2))
        self.assertEqual(self.run.exit_investment.call_count, 2)
        self.assertEqual(sum(call.args == STEPS[0] for call in self.run.advance.call_args_list), 2)
        self.run.read_modifiers.assert_not_called()

    def test_unknown_cards_stop_without_refreshing_or_exiting(self):
        self.run.read_refresh_count = Mock()
        for cards in (CARDS[:2], [CARDS[0], CARDS[1], CARDS[0]]):
            with self.subTest(cards=cards):
                self.run.advance.reset_mock()
                self.run.read_investments.return_value = {"matched": cards}
                result = self.opening(targets=(CARDS[0],), rounds=2)
                self.assertEqual((result["outcome"], result["page"], result["round"]), ("unknown", "investment", 1))
                self.assertEqual(self.run.advance.call_count, 5)
                self.run.read_refresh_count.assert_not_called()
                self.run.exit_investment.assert_not_called()

    def test_unknown_card_after_refresh_stops_even_with_a_known_target(self):
        self.run.read_investments.side_effect = [
            {"matched": CARDS},
            {"matched": [CARDS[0], "青梅牛马"]},
        ]
        self.run.read_refresh_count = Mock(side_effect=[1, 0])
        result = self.opening(targets=("青梅牛马",), rounds=2)
        self.assertEqual((result["outcome"], result["page"], result["round"]), ("unknown", "investment", 1))
        self.assertTrue(result["investment"]["refreshed"])
        self.assertEqual(self.run.advance.call_count, 6)
        self.run.exit_investment.assert_not_called()

    def test_modifier_miss_does_not_select_an_unknown_investment_set(self):
        self.run.read_investments.return_value = {"matched": CARDS[:2]}
        result = self.opening(required=("战争边疆",), rounds=2)
        self.assertEqual((result["outcome"], result["page"], result["round"]), ("unknown", "investment", 1))
        self.assertEqual(result["reason"], "unconfirmed_exit_cards")
        self.assertEqual(self.run.advance.call_count, 5)
        self.run.exit_investment.assert_not_called()

    def test_exit_card_verification_retries_only_inconclusive_frames(self):
        run = Run.__new__(Run)
        run.input_count = 0
        run.root = Path(".")
        for results, expected_frames, error in (
            ([None, True], 2, "before-click frame"),
            ([None, False], 2, "页面内容发生变化"),
            ([None, None, None], 3, "无法复核全部投资卡"),
        ):
            with self.subTest(results=results):
                images = [Mock() for _ in range(3)]
                for image in images:
                    image.save.side_effect = OSError("before-click frame")
                run.observe = Mock(side_effect=[("investment", image, {}) for image in images])
                verify = Mock(side_effect=results)
                with self.assertRaisesRegex((RuntimeError, OSError), error):
                    run.advance("investment", CARD_POINTS[0], ("confirm_ready",), 8,
                                verify=verify, verify_retries=2)
                self.assertEqual(run.observe.call_count, expected_frames)
                self.assertEqual([call.args[0] for call in verify.call_args_list], images[:expected_frames])
                saved = [image for image in images if image.save.called]
                self.assertEqual(saved, [images[1]] if results[-1] is True else [])

    def test_unknown_modifiers_stop_before_next_page(self):
        self.run.read_modifiers.return_value = None
        result = self.opening(excluded=("沉重脚步",), targets=("青梅牛马",))
        self.assertEqual((result["outcome"], result["page"]), ("unknown", "modifiers"))
        self.assertEqual(self.run.advance.call_count, 3)
        self.run.read_investments.assert_not_called()

    def test_board_exit_retry_only_when_board_is_confirmed_again(self):
        step = next(step for step in EXIT_STEPS if step[0] == "board")
        unchanged = PageTimeout("等待 abandon 超时。")
        unknown = PageTimeout("无法确认当前页面。")
        scenarios = [
            ("normal", ["abandon"], 1, None),
            ("late_dialog", [unchanged, "abandon"], 1, None),
            ("retry_success", [unchanged, "board", "board", "abandon"], 2, None),
            ("retry_failed", [unchanged, "board", "board", unchanged], 2, unchanged),
            ("unknown_page", [unchanged, unknown], 1, unknown),
        ]
        geometry = {"origin": (0, 0), "size": (1600, 900)}
        for label, observations, clicks, error in scenarios:
            with self.subTest(label=label):
                run = Run.__new__(Run)
                run.root = Path(".")
                run.hwnd, run.pid = 1, 2
                run.input_count = run.completed_rounds = 0
                run.check_stop = Mock()
                run.event = Mock()
                run.matches = Mock(return_value=False)
                run.controller = Mock()
                frames = [
                    entry if isinstance(entry, RuntimeError)
                    else (entry, Mock(), {**geometry, "content": (0, 1600, 900)})
                    for entry in ["board", *observations]
                ]
                run.observe = Mock(side_effect=frames)
                with (
                    patch("live_smoke.KEY_STATE", return_value=0),
                    patch("live_smoke.probe.window_from_point", return_value=run.hwnd),
                    patch("live_smoke.probe.root_window", return_value=run.hwnd),
                    patch("live_smoke.probe.client_geometry", return_value=geometry),
                    patch("live_smoke.time.sleep"),
                ):
                    if error is None:
                        self.assertEqual(run.advance(*step, retry_board_exit=True), "abandon")
                    else:
                        with self.assertRaises(PageTimeout) as raised:
                            run.advance(*step, retry_board_exit=True)
                        self.assertIs(raised.exception, error)
                self.assertEqual(run.controller.post_click.call_count, clicks)
                self.assertEqual({call.args for call in run.controller.post_click.call_args_list}, {step[1]})
                if label == "retry_success":
                    self.assertEqual(run.observe.call_args_list[2].args[0], ("abandon", "board"))
                    run.event.assert_any_call("board_exit_retry", action=1, page="board", completedRounds=0)
                    run.matches.assert_called_once_with(frames[3][1], "abandon")

    def test_live_background_return_home_enables_board_exit_retry(self):
        self.run.require_foreground = False
        self.run.page_reader = Mock()
        self.run.completed_rounds = 0

        self.run.return_home("board")

        retries = [call.args[0] for call in self.run.advance.call_args_list if call.kwargs["retry_board_exit"]]
        self.assertEqual(retries, ["board"])
        self.assertEqual(self.run.completed_rounds, 1)

    def test_minimized_background_window_is_rejected_before_controller_connects(self):
        with (
            patch("live_smoke.probe.client_geometry", side_effect=RuntimeError("最小化")) as geometry,
            patch("live_smoke.probe.Win32Controller") as controller,
        ):
            with self.assertRaisesRegex(RuntimeError, "最小化"):
                Run(1, 2, {}, [], Path("."), require_foreground=False)
        geometry.assert_called_once_with(1, 2, require_foreground=False)
        controller.assert_not_called()

    def test_late_overlay_is_dismissed_once_before_board_exit(self):
        overlay_step, board_step = EXIT_STEPS[:2]
        geometry = {"origin": (0, 0), "size": (1600, 900)}
        unresolved = PageTimeout("等待 board 超时。")
        for outcome in ("abandon", unresolved):
            with self.subTest(outcome=outcome):
                run = Run.__new__(Run)
                run.root = Path(".")
                run.hwnd = run.pid = 1
                run.input_count = run.completed_rounds = 0
                run.event = run.check_stop = run.settle = Mock()
                run.controller = Mock()
                image = Mock(height=900, info={})
                states = ["board_overlay", "board_overlay", "board"]
                states += ["board", outcome] if outcome == "abandon" else [outcome]
                run.observe = Mock(side_effect=[
                    entry if isinstance(entry, PageTimeout)
                    else (entry, image, {**geometry, "content": (0, 1600, 900)})
                    for entry in states
                ])
                with (
                    patch("live_smoke.KEY_STATE", return_value=0),
                    patch("live_smoke.probe.window_from_point", return_value=run.hwnd),
                    patch("live_smoke.probe.root_window", return_value=run.hwnd),
                    patch("live_smoke.probe.client_geometry", return_value=geometry),
                    patch("live_smoke.time.sleep"),
                ):
                    if outcome == "abandon":
                        self.assertEqual(run.advance(*board_step, allow_late_overlay=True), "abandon")
                    else:
                        with self.assertRaises(PageTimeout):
                            run.advance(*board_step, allow_late_overlay=True)
                self.assertEqual(run.observe.call_args_list[0].args[0], ("board", "board_overlay"))
                clicks = [call.args for call in run.controller.post_click.call_args_list]
                self.assertEqual(clicks, [overlay_step[1], board_step[1]] if outcome == "abandon" else [overlay_step[1]])
                run.event.assert_any_call("late_board_overlay", previous="board", completedRounds=0)

    def test_modifier_read_requires_four_known_slots_and_accepts_observed_icons(self):
        raw = ["第 一 位 面 强 化", "！ 沉 重 脚 步", "之 同 步 行 动", "會 首 领 强 化"]
        self.assertEqual(confirmed_modifiers(raw, self.names), tuple(sorted(MODIFIERS)))
        self.assertIsNone(confirmed_modifiers(raw[:3], self.names))
        self.assertIsNone(confirmed_modifiers([*raw[:3], "未知首领强化"], self.names))

    def test_modifier_ocr_requires_one_line_in_each_slot(self):
        lines = [{"text": name, "y": (index + 0.5) / 4} for index, name in enumerate(MODIFIERS)]
        self.assertEqual(confirmed_modifiers(modifier_slot_text(lines[::-1]), self.names), tuple(sorted(MODIFIERS)))
        self.assertIsNone(confirmed_modifiers(modifier_slot_text(lines[:3] + [lines[0]]), self.names))

    def test_modifier_crops_include_faint_text_after_bright_icons(self):
        with Image.new("RGB", (1600, 900)) as frame:
            draw = ImageDraw.Draw(frame)
            colors = ["white", (100, 94, 110), (95, 92, 113), "white"]
            for x, color in zip((266, 440, 590, 740), colors):
                draw.rectangle((x, 812, x + 15, 830), fill="white")
                draw.rectangle((x + 24, 815, x + 104, 830), fill=color)
            slots = modifier_slot_crops(frame)
            self.assertEqual([faint for _, faint in slots], [False, True, True, False])
            for index in (1, 2):
                crop, _ = slots[index]
                captured_colors = {color for _, color in crop.getcolors()}
                self.assertIn(colors[index], captured_colors)
                self.assertNotIn((255, 255, 255), captured_colors)

    def test_confirmation_window_uses_startup_and_recent_timings_with_bounds(self):
        self.assertEqual(confirmation_window(8, [], 1), 8)
        self.assertEqual(confirmation_window(8, [], 3), 11)
        self.assertEqual(confirmation_window(8, [2, 1], 1), 6)
        self.assertEqual(confirmation_window(8, [2, 6], 1), 11)
        self.assertEqual(confirmation_window(8, [40], 1), 12)

    def test_live_page_requires_labels_in_their_own_regions_on_each_frame(self):
        header = {"text": "货 币 战 争", "y": 0.2}
        button = {"text": "开 始「货 币 战 争」", "y": 0.8}
        read = Mock(side_effect=[
            [header, button],
            [{**header, "y": 0.8}, {**button, "y": 0.2}],
            [button],
            [header, {**button, "text": "开始货币找争"}],
            [{**button, "text": "开始货币找争"}],
        ])
        reader = PageReader(read, term_key, Mock())
        with Image.new("RGB", (1600, 900)) as frame:
            self.assertTrue(reader.matches(frame, "home"))
            self.assertTrue(reader.matches(frame, "home"))
            read.assert_called_once()
            with frame.copy() as next_frame:
                self.assertFalse(reader.matches(next_frame, "home"))
            with frame.copy() as partial_frame:
                self.assertFalse(reader.matches(partial_frame, "home"))
            with frame.copy() as mistyped_button_frame:
                self.assertTrue(reader.matches(mistyped_button_frame, "home"))
            with frame.copy() as button_only_frame:
                self.assertFalse(reader.matches(button_only_frame, "home"))

    def test_details_accepts_observed_next_page_typo_only_with_details_title(self):
        read = Mock()
        reader = PageReader(read, term_key, Mock())
        cases = [
            ("对局未完成", "下一页", True),
            ("对局未完成", "下首", True),
            ("挑战失败", "下首", False),
            ("对局未完成", "下一步", False),
            ("", "下首", False),
        ]
        for title, button, expected in cases:
            with self.subTest(title=title, button=button), Image.new("RGB", (1600, 900)) as frame:
                read.return_value = [{"text": title, "y": 0.2}, {"text": button, "y": 0.8}]
                self.assertEqual(reader.matches(frame, "details"), expected)

    def test_board_overlay_matches_observed_split_prompt_in_button_region(self):
        title = {"text": "本局奇遇", "y": 0.25}
        first = {"text": "点击空", "y": 0.75}
        second = {"text": "处继续", "y": 0.75}
        reader = PageReader(Mock(side_effect=[
            [title, first, second],
            [title, first],
            [title, first, {**second, "y": 0.25}],
            [first, second],
        ]), term_key, Mock())
        for expected in (True, False, False, False):
            with Image.new("RGB", (1600, 900)) as frame:
                self.assertEqual(reader.matches(frame, "board_overlay"), expected)

    def test_wait_mouse_idle_resets_on_move_and_button_press(self):
        now = [0.0]
        positions = iter([(0, 0), (5, 0), (5, 0), (5, 0), (5, 0), (5, 0), (5, 0)])
        presses = iter([False, False, True, False, False, False])
        waits = []
        stop = Mock()

        def sleep(seconds):
            now[0] += seconds

        def read_key(vk):
            if vk == 1:
                return -32768 if next(presses, False) else 0
            return 0

        result = wait_mouse_idle(
            0.1,
            1.0,
            check_stop=stop,
            cursor_fn=lambda: next(positions, (5, 0)),
            key_fn=read_key,
            clock=lambda: now[0],
            sleep=sleep,
            on_wait=waits.append,
        )
        self.assertEqual(result, (5, 0))
        self.assertEqual(waits, [0.1])
        # Initial read (0.0) -> move (0.05) -> press (0.10) -> idle >= 0.1s finishes at 0.25.
        self.assertGreaterEqual(now[0], 0.20)

    def test_wait_mouse_idle_times_out_when_cursor_keeps_moving(self):
        now = [0.0]
        step = [0]

        def move():
            step[0] += 1
            return (step[0], 0)

        def sleep(seconds):
            now[0] += seconds

        with self.assertRaisesRegex(RuntimeError, "等待鼠标闲置超时"):
            wait_mouse_idle(
                0.2,
                0.3,
                check_stop=Mock(),
                cursor_fn=move,
                key_fn=lambda vk: 0,
                clock=lambda: now[0],
                sleep=sleep,
            )


if __name__ == "__main__":
    unittest.main()
