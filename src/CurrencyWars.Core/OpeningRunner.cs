using System.Diagnostics;

namespace CurrencyWars.Core;

public interface IGameScreen
{
    Task<ScreenText> ReadAsync(CancellationToken cancellationToken);
    void Click(ScreenText observedScreen, Position position, CancellationToken cancellationToken);
}

public sealed record OpeningResult(int Rounds, bool Matched, string Message);

public sealed class OpeningRunner(
    IGameScreen game, OpeningProfile profile, Action<string> report,
    TimeSpan? pollInterval = null, TimeSpan? stageTimeout = null)
{
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(350);
    private readonly TimeSpan _stageTimeout = stageTimeout ?? TimeSpan.FromSeconds(22);

    public async Task<OpeningResult> RunAsync(OpeningSettings settings, CancellationToken token)
    {
        settings.Validate();
        string[] required = settings.Required;
        string[] excluded = settings.Excluded;
        string[] investments = settings.Investments;

        var entrance = await WaitAsync("货币战争入口", screen => screen.Has(profile.Entrance), token);
        for (int round = 1; round <= settings.MaxRounds; round++)
        {
            report($"第 {round}/{settings.MaxRounds} 轮");
            ClickLabel(entrance, profile.Entrance, "开始货币战争", token);
            var mode = await WaitAsync("标准博弈", screen =>
                screen.Has(profile.StandardMode) || screen.Has(profile.StartMatch), token);
            if (!mode.Has(profile.StartMatch))
            {
                ClickLabel(mode, profile.StandardMode, "进入标准博弈", token);
                mode = await WaitAsync("开始对局", screen => screen.Has(profile.StartMatch), token);
            }

            ClickLabel(mode, profile.StartMatch, "开始对局", token);
            var modifiers = await WaitAsync("敌人难度 / 局外词条", IsModifierPage, token,
                screen => Signature(screen.In(profile.ModifierTerms)));
            string[] banned = FindTerms(modifiers, excluded);
            string[] hits = FindTerms(modifiers, required);
            bool modifierMatch = banned.Length == 0 && (required.Length == 0
                || (settings.RequireAllModifiers ? hits.Length == required.Length : hits.Length > 0));
            report(banned.Length > 0
                ? $"命中排除词条 · {string.Join("、", banned)}"
                : $"局外词条{(modifierMatch ? "通过" : "未命中")}{(hits.Length > 0 ? $" · {string.Join("、", hits)}" : "")}");
            if (modifierMatch && investments.Length == 0)
            {
                return Match(round, "已命中局外词条，停在词条页。");
            }

            ClickLabel(modifiers, profile.ModifierNext, "进入投资环境", token);
            ScreenText choices = await OpenInvestmentsAsync(token);
            var cards = ReadCards(choices);
            string? target = investments.FirstOrDefault(term => cards.Any(card => card.Any(line =>
                ScreenText.Matches(line.Text, term, exact: true))));
            report($"投资环境 · {string.Join(" / ", cards.Select(card => card[0].Text))}");
            if (modifierMatch && target is not null)
            {
                return Match(round, $"已命中「{target}」，停在投资环境选择页。");
            }

            report("本轮未命中，开始退出结算。");
            ChooseSafeCard(choices, cards, "选择普通投资以退出本轮", token);
            await FinishInvestmentAsync(token);
            entrance = await ReturnToEntranceAsync(token);
        }

        return new OpeningResult(settings.MaxRounds, false, $"已尝试 {settings.MaxRounds} 轮，未命中。已返回货币战争入口。");
    }

    private async Task<ScreenText> OpenInvestmentsAsync(CancellationToken token)
    {
        bool dismissedOverlay = false;
        int entryClicks = 0;
        while (true)
        {
            var screen = await WaitAsync("投资环境", frame => IsInvestmentChoice(frame)
                || (!dismissedOverlay && frame.Has(profile.ContinueOverlay))
                || (entryClicks < 2 && IsInvestmentEntry(frame)), token, InvestmentSignature);
            if (IsInvestmentChoice(screen))
            {
                return screen;
            }

            if (!dismissedOverlay && screen.Has(profile.ContinueOverlay))
            {
                ClickLabel(screen, profile.ContinueOverlay, "继续到投资环境", token);
                dismissedOverlay = true;
                continue;
            }

            ChooseSafeCard(screen, ReadCards(screen), "进入普通投资环境", token);
            entryClicks++;
            await Task.Delay(TimeSpan.FromTicks(_pollInterval.Ticks * 3), token);
        }
    }

    private async Task FinishInvestmentAsync(CancellationToken token)
    {
        var screen = await WaitAsync("投资确认或备战页", frame =>
            frame.Has(profile.Board) || frame.Has(profile.ConfirmInvestment), token);
        if (!screen.Has(profile.Board))
        {
            ClickLabel(screen, profile.ConfirmInvestment, "确认投资", token);
            screen = await WaitAsync("备战页", frame => frame.Has(profile.Board), token);
        }

        report("已识别备战页，打开退出确认。");
        game.Click(screen, profile.ExitBoard, token);
        var dialog = await WaitAsync("放弃并结算", frame => frame.Has(profile.Abandon), token);
        ClickLabel(dialog, profile.Abandon, "放弃并结算", token);
    }

    private async Task<ScreenText> ReturnToEntranceAsync(CancellationToken token)
    {
        bool clickedReturn = false;
        var usedLabels = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var next = profile.SettlementNext with
            {
                Labels = profile.SettlementNext.Labels.Where(label => !usedLabels.Contains(label)).ToArray()
            };
            var page = await WaitAsync("结算页或货币战争入口", frame => frame.Has(profile.Entrance)
                || (!clickedReturn && (frame.Has(profile.SettlementReturn) || frame.Has(next))), token);
            if (page.Has(profile.Entrance))
            {
                report("已返回货币战争入口。");
                return page;
            }

            if (page.Has(profile.SettlementReturn))
            {
                ClickLabel(page, profile.SettlementReturn, "返回货币战争", token);
                clickedReturn = true;
                continue;
            }

            var active = next.Labels.First(label => page.Has(next with { Labels = [label] }));
            ClickLabel(page, next with { Labels = [active] }, $"结算 · {active}", token);
            usedLabels.Add(active);
        }
    }

    private bool IsModifierPage(ScreenText screen) => screen.Has(profile.ModifierNext)
        && screen.Has(profile.ModifierHints, exact: false)
        && screen.In(profile.ModifierTerms).Any();

    private string[] FindTerms(ScreenText screen, string[] terms) => terms.Where(term =>
        screen.In(profile.ModifierTerms).Any(line => ScreenText.Matches(line.Text, term, exact: false))).ToArray();

    private bool IsInvestmentEntry(ScreenText screen) => screen.Has(profile.InvestmentEntry, exact: false)
        && ReadCards(screen).All(card => card.Length > 0);

    private bool IsInvestmentChoice(ScreenText screen) => screen.Has(profile.InvestmentChoices, exact: false)
        && ReadCards(screen).All(card => card.Length > 0);

    private TextLine[][] ReadCards(ScreenText screen) => profile.InvestmentCards
        .Select(area => screen.In(area).Where(line => ScreenText.Normalize(line.Text).Length >= 2)
            .OrderBy(line => line.Center.Y).ToArray()).ToArray();

    private string InvestmentSignature(ScreenText screen)
    {
        bool choice = IsInvestmentChoice(screen);
        if (!choice && screen.Has(profile.ContinueOverlay))
        {
            return "overlay";
        }

        return (choice ? "choice:" : "entry:")
            + string.Join("|", ReadCards(screen).Select(card => ScreenText.Normalize(card[0].Text)));
    }

    private static string Signature(IEnumerable<TextLine> lines) =>
        string.Join(",", lines.Select(line => ScreenText.Normalize(line.Text)).Order(StringComparer.Ordinal));

    private void ChooseSafeCard(ScreenText screen, TextLine[][] cards, string reason, CancellationToken token)
    {
        foreach (int index in new[] { 1, 0, 2 })
        {
            TextLine[] card = cards[index];
            if (card.Length > 0 && !card.Any(line => profile.SpecialInvestments.Any(term =>
                ScreenText.Matches(line.Text, term, exact: false))))
            {
                report($"{reason} · {card[0].Text}");
                game.Click(screen, card[0].Center, token);
                return;
            }
        }

        throw new InvalidOperationException("没有识别到可用于退出流程的普通投资卡，已停在当前页面。");
    }

    private async Task<ScreenText> WaitAsync(string stage, Func<ScreenText, bool> predicate,
        CancellationToken token, Func<ScreenText, string>? stableSignature = null)
    {
        report($"等待{stage}");
        var timer = Stopwatch.StartNew();
        string? previous = null;
        do
        {
            var screen = await game.ReadAsync(token);
            token.ThrowIfCancellationRequested();
            if (predicate(screen))
            {
                if (stableSignature is null)
                {
                    return screen;
                }

                string signature = stableSignature(screen);
                if (signature == previous)
                {
                    return screen;
                }

                previous = signature;
            }
            else
            {
                previous = null;
            }

            await Task.Delay(_pollInterval, token);
        } while (timer.Elapsed < _stageTimeout);

        throw new TimeoutException($"等待「{stage}」超时，已停止操作。");
    }

    private void ClickLabel(ScreenText screen, ButtonLabel label, string action, CancellationToken token)
    {
        Position position = screen.Locate(label)
            ?? throw new InvalidOperationException($"无法唯一定位「{action}」，已停止操作。");
        report(action);
        game.Click(screen, position, token);
        // The platform delays its next read after a click; each step still verifies the new page.
    }

    private OpeningResult Match(int round, string message)
    {
        report(message);
        return new OpeningResult(round, true, message);
    }
}
