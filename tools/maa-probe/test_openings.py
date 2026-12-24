import unittest
from pathlib import Path
from unittest.mock import Mock

from PIL import Image

from live_smoke import CARD_POINTS, Run, STEPS, confirmed_modifiers, term_key, wait_mouse_idle
from page_reader import PageReader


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

    def test_any_modifier_match_stops_before_next_page(self):
        result = self.opening(required=("同步行动", "战争边疆"))
        self.assertEqual((result["outcome"], result["page"]), ("matched", "modifiers"))
        self.assertEqual(self.run.advance.call_count, 3)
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

    def test_modifier_read_requires_four_known_slots_and_accepts_observed_icons(self):
        raw = ["第 一 位 面 强 化", "！ 沉 重 脚 步", "之 同 步 行 动", "會 首 领 强 化"]
        self.assertEqual(confirmed_modifiers(raw, self.names), tuple(sorted(MODIFIERS)))
        self.assertIsNone(confirmed_modifiers(raw[:3], self.names))
        self.assertIsNone(confirmed_modifiers([*raw[:3], "未知首领强化"], self.names))

    def test_live_page_requires_labels_in_their_own_regions_on_each_frame(self):
        header = {"text": "货 币 战 争", "y": 0.2}
        button = {"text": "开 始「货 币 战 争」", "y": 0.8}
        read = Mock(side_effect=[
            [header, button],
            [{**header, "y": 0.8}, {**button, "y": 0.2}],
            [button],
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
