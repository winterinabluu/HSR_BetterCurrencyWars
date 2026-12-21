using System.Diagnostics;

namespace CurrencyWars.Core;

public interface IGameScreen
{
    Task<ScreenText> ReadAsync(CancellationToken cancellationToken);
    void Click(ScreenText observedScreen, Position position, CancellationToken cancellationToken);
}

public sealed class GameFrameChangedException : Exception;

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
            await ClickLabelAsync(entrance, profile.Entrance, "开始货币战争", token);
            var mode = await WaitAsync("标准博弈", screen =>
                screen.Has(profile.StandardMode) || screen.Has(profile.StartMatch), token);
            if (!mode.Has(profile.StartMatch))
            {
                await ClickLabelAsync(mode, profile.StandardMode, "进入标准博弈", token);
                mode = await WaitAsync("开始对局", screen => screen.Has(profile.StartMatch), token);
            }

            await ClickLabelAsync(mode, profile.StartMatch, "开始对局", token);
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

            await ClickLabelAsync(modifiers, profile.ModifierNext, "进入投资环境", token, IsModifierPage);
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
            await ChooseSafeCardAsync(choices, cards, "选择普通投资以退出本轮", IsInvestmentChoice, token);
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
                await ClickLabelAsync(screen, profile.ContinueOverlay, "继续到投资环境", token);
                dismissedOverlay = true;
                continue;
            }

            await ChooseSafeCardAsync(screen, ReadCards(screen), "进入普通投资环境",
                frame => IsInvestmentEntry(frame) && !IsInvestmentChoice(frame), token);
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
            await ClickLabelAsync(screen, profile.ConfirmInvestment, "确认投资", token);
            screen = await WaitAsync("备战页", frame => frame.Has(profile.Board), token);
        }

        report("已识别备战页，打开退出确认。");
        await ClickWithRecoveryAsync(screen, profile.ExitBoard, "备战页", frame => frame.Has(profile.Board),
            _ => profile.ExitBoard, token);
        var dialog = await WaitAsync("放弃并结算", frame => frame.Has(profile.Abandon), token);
        await ClickLabelAsync(dialog, profile.Abandon, "放弃并结算", token);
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
                await ClickLabelAsync(page, profile.SettlementReturn, "返回货币战争", token);
                clickedReturn = true;
                continue;
            }

            var active = next.Labels.First(label => page.Has(next with { Labels = [label] }));
            await ClickLabelAsync(page, next with { Labels = [active] }, $"结算 · {active}", token);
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

    private async Task ChooseSafeCardAsync(ScreenText screen, TextLine[][] cards, string reason,
        Func<ScreenText, bool> isSamePage, CancellationToken token)
    {
        foreach (int index in new[] { 1, 0, 2 })
        {
            TextLine[] card = cards[index];
            if (card.Length > 0 && !card.Any(line => profile.SpecialInvestments.Any(term =>
                ScreenText.Matches(line.Text, term, exact: false))))
            {
                report($"{reason} · {card[0].Text}");
                string signature = InvestmentSignature(screen);
                var title = new ButtonLabel(profile.InvestmentCards[index], [card[0].Text]);
                await ClickWithRecoveryAsync(screen, card[0].Center, reason,
                    frame => isSamePage(frame) && InvestmentSignature(frame) == signature && frame.Locate(title) is not null,
                    frame => frame.Locate(title)!.Value, token);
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
        string? pause = null;
        do
        {
            var screen = await game.ReadAsync(token);
            token.ThrowIfCancellationRequested();
            if (screen.PauseReason is not null)
            {
                timer.Stop();
                previous = null;
                if (pause != screen.PauseReason)
                {
                    pause = screen.PauseReason;
                    report(pause);
                }
                await Task.Delay(_pollInterval, token);
                continue;
            }
            if (pause is not null)
            {
                pause = null;
                report($"已恢复 · 等待{stage}");
                timer.Start();
            }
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
        } while (pause is not null || timer.Elapsed < _stageTimeout);

        throw new TimeoutException($"等待「{stage}」超时，已停止操作。");
    }

    private async Task ClickLabelAsync(ScreenText screen, ButtonLabel label, string action,
        CancellationToken token, Func<ScreenText, bool>? context = null)
    {
        Position position = screen.Locate(label)
            ?? throw new InvalidOperationException($"无法唯一定位「{action}」，已停止操作。");
        report(action);
        await ClickWithRecoveryAsync(screen, position, action,
            frame => (context is null || context(frame)) && frame.Locate(label) is not null,
            frame => frame.Locate(label)!.Value, token);
    }

    private async Task ClickWithRecoveryAsync(ScreenText screen, Position position, string stage,
        Func<ScreenText, bool> stillVisible, Func<ScreenText, Position> locate, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                game.Click(screen, position, token);
                return;
            }
            catch (GameFrameChangedException) when (attempt < 8)
            {
                await Task.Delay(_pollInterval, token);
                screen = await WaitAsync($"重新定位「{stage}」", stillVisible, token);
                position = locate(screen);
            }
            catch (GameFrameChangedException)
            {
                throw new InvalidOperationException($"连续多次无法重新定位「{stage}」。请检查游戏窗口是否被遮挡。");
            }
        }
    }

    private OpeningResult Match(int round, string message)
    {
        report(message);
        return new OpeningResult(round, true, message);
    }
}
