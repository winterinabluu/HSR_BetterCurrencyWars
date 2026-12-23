import unittest
from unittest.mock import Mock

from live_smoke import Run, STEPS, confirmed_modifiers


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
        self.run.read_investments.return_value = {"matched": CARDS[:2]}
        result = self.opening(targets=("青梅牛马",), rounds=2)
        self.assertEqual((result["outcome"], result["page"], result["round"]), ("unknown", "investment", 1))
        self.assertEqual(self.run.advance.call_count, 5)
        self.run.exit_investment.assert_not_called()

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


if __name__ == "__main__":
    unittest.main()
