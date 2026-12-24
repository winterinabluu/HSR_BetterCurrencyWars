using System.Text.Json;
using CurrencyWars.Core;

namespace CurrencyWars.Tests;

public sealed class OpeningRunnerTests
{
    private static readonly OpeningProfile Profile = OpeningProfile.Load(Path.Combine(AppContext.BaseDirectory, "opening.zh-CN.json"));
    private static readonly ScreenText Entrance = Frame(("开始「货币战争」", 0.82, 0.90));
    private static readonly ScreenText Standard = Frame(("进入标准博弈", 0.82, 0.90));
    private static readonly ScreenText Start = Frame(("开始对局", 0.82, 0.90));
    private static readonly ScreenText Overlay = Frame(("点击空白处继续", 0.5, 0.85));
    private static readonly ScreenText InvestmentEntry = Cards("投资环境", 0.10, "经济基础", "蓝海", "安全投资");
    private static readonly ScreenText Confirm = Frame(("确认", 0.565, 0.91));
    private static readonly ScreenText Board = Frame(("备战阶段", 0.50, 0.10));
    private static readonly ScreenText Abandon = Frame(("放弃并结算", 0.39, 0.69));
    private static readonly ScreenText Next = Frame(("下一步", 0.50, 0.83));
    private static readonly ScreenText NextPage = Frame(("下一页", 0.50, 0.83));
    private static readonly ScreenText Return = Frame(("返回货币战争", 0.50, 0.83));

    [Theory]
    [InlineData("""{"MaxRounds":10}""", false, false)]
    [InlineData("""{"UseForegroundFramePool":true}""", true, true)]
    [InlineData("""{"UseForegroundFramePool":true,"BackgroundMode":true}""", true, false)]
    public void ForegroundFramePoolIsAnExplicitCompatibilityOption(string json, bool savedChoice, bool enabled)
    {
        var settings = Assert.IsType<OpeningSettings>(JsonSerializer.Deserialize<OpeningSettings>(json));
        Assert.Equal(savedChoice, settings.UseForegroundFramePool);
        Assert.Equal(enabled, settings.ForegroundFramePoolEnabled);
        Assert.Equal(settings, JsonSerializer.Deserialize<OpeningSettings>(JsonSerializer.Serialize(settings)));
    }

    [Fact]
    public async Task ModifierOnlyHitStopsBeforeInvestment()
    {
        var game = new ScriptedGame(Entrance, Standard, Start, Terms("忍无可忍"));
        var result = await Run(game, new() { RequiredModifiers = "忍无可忍" });

        Assert.True(result.Matched);
        Assert.Equal(1, result.Rounds);
        Assert.Equal(3, game.Clicks.Count);
    }

    [Fact]
    public async Task EntranceAcceptsLatinNoiseObservedInReportedScreenshot()
    {
        var reportedOcr = Frame(("' 、 · “ 开 始 r 货 币 战 争", 0.765, 0.954),
            ("货 币 战 争", 0.079, 0.018));
        var game = new ScriptedGame(reportedOcr, Standard, Start, Terms("忍无可忍"));
        var result = await Run(game, new() { RequiredModifiers = "忍无可忍" });

        Assert.True(result.Matched);
        Assert.Equal(new Position(0.765, 0.954), game.Clicks[0].Position);
    }

    [Fact]
    public async Task PauseDoesNotConsumePageTimeoutAndMovedClickUsesNewFrame()
    {
        var moved = Frame(("开始货币战争", 0.84, 0.92));
        var game = new ScriptedGame(Entrance, Start, Terms("忍无可忍"))
        {
            PausedFrames = 30,
            MoveOnFirstClick = moved
        };
        var result = await Run(game, new() { RequiredModifiers = "忍无可忍" }, timeoutMs: 25);

        Assert.True(result.Matched);
        Assert.Same(moved, game.Clicks[0].Screen);
        Assert.Equal(new Position(0.84, 0.92), game.Clicks[0].Position);
    }

    [Fact]
    public void CatalogMergesManualAndFormerlySelectedNames()
    {
        var catalog = OpeningCatalog.Parse("""
            { "revision": 1, "modifiers": ["忍无可忍"], "investments": ["银·金·彩"] }
            """);
        string[] merged = OpeningCatalog.Merge(catalog.Investments, ["银金彩", "英雄登场"], ["彩虹时代"]);
        Assert.Equal(["银·金·彩", "英雄登场", "彩虹时代"], merged);
        Assert.Throws<InvalidDataException>(() => OpeningCatalog.Parse("""
            { "revision": 1, "modifiers": ["忍无可忍"], "investments": [] }
            """));
    }

    [Fact]
    public void KnownInvestmentsStayOutOfEnemyModifierChoices()
    {
        const string invitation = "梦境交织邀请";
        var catalog = new OpeningCatalog(4, ["忍无可忍", invitation], ["英雄登场"]);
        string[] modifiers = OpeningCatalog.Merge(catalog.Modifiers, ["梦境 交织邀请", "自定义词条"],
            ["英雄登场", "历史选择"]);

        Assert.Equal(["忍无可忍", "自定义词条", "历史选择"], catalog.ExcludeInvestments(modifiers, [invitation]));
        Assert.Equal([invitation, "英雄登场"], OpeningCatalog.Merge([invitation], catalog.Investments));
    }

    [Fact]
    public async Task MissingInvestmentReturnsToEntranceAndSecondRoundStopsAtChoices()
    {
        var matching = Cards("剩余次数 1", 0.87, "彩 虹 时 代", "普通投资", "头彩");
        var missing = Cards("剩余次数 1", 0.87, "黄金投资", "普通投资", "白银投资");
        var game = new ScriptedGame(Entrance, Standard, Start, Terms("忍无可忍"), Overlay, InvestmentEntry,
            missing, Confirm, Board, Abandon, Next, NextPage, Return, Entrance, Standard, Start,
            Terms("忍无可忍"), matching);
        var result = await Run(game, new() { RequiredModifiers = "忍无可忍", TargetInvestments = "彩虹时代,头彩" });

        Assert.True(result.Matched);
        Assert.Equal(2, result.Rounds);
        Assert.Contains("彩虹时代", result.Message);
        Assert.DoesNotContain(game.Clicks, click => ReferenceEquals(click.Screen, matching));
        Assert.Contains(game.Clicks, click => ReferenceEquals(click.Screen, Board) && click.Position == Profile.ExitBoard);
        Assert.Contains(game.Clicks, click => ReferenceEquals(click.Screen, InvestmentEntry) && click.Position.X == 0.23);
    }

    [Theory]
    [InlineData("忍无可忍", "能量逃逸")]
    [InlineData("忍无可忍,第二位面强化", "其他词条")]
    public async Task ExclusionOrMissingRequiredModifierOverridesMatchingInvestment(string required, string secondTerm)
    {
        var choices = Cards("剩余次数 1", 0.87, "彩虹时代", "普通投资", "头彩");
        var game = new ScriptedGame(Entrance, Start, Terms("忍无可忍", secondTerm), choices,
            Confirm, Board, Abandon, Next, Return, Entrance);
        var result = await Run(game, new()
        {
            RequiredModifiers = required,
            RequireAllModifiers = true,
            ExcludedModifiers = "能量逃逸",
            TargetInvestments = "彩虹时代",
            MaxRounds = 1
        });

        Assert.False(result.Matched);
        Assert.Equal(1, result.Rounds);
        Assert.Same(Return, game.Clicks[^1].Screen);
    }

    [Fact]
    public async Task UnknownPageTimesOutWithoutAnyInput()
    {
        var game = new ScriptedGame(Frame(("开始对局", 0.82, 0.90)));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Run(game, new() { TargetInvestments = "彩虹时代" }, timeoutMs: 15));

        Assert.Empty(game.Clicks);
    }

    [Fact]
    public async Task UnstableModifierReadingDoesNotCauseAFalseHit()
    {
        var game = new ScriptedGame(Entrance, Standard, Start, Terms("能量逃逸"));
        game.VaryLastFrame = Terms("忍无可忍");
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Run(game, new() { RequiredModifiers = "忍无可忍" }, timeoutMs: 20));

        Assert.Equal(3, game.Clicks.Count);
    }

    [Fact]
    public async Task DuplicateButtonsStopWithoutClickingEitherOne()
    {
        var game = new ScriptedGame(Frame(("开始货币战争", 0.75, 0.88), ("开始货币战争", 0.88, 0.92)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(game, new() { TargetInvestments = "彩虹时代" }));

        Assert.Empty(game.Clicks);
    }

    [Fact]
    public async Task CancellationStopsBeforeFirstInput()
    {
        var game = new ScriptedGame(Entrance);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpeningRunner(game, Profile, _ => { })
            .RunAsync(new OpeningSettings { TargetInvestments = "彩虹时代" }, stop.Token));
        Assert.Empty(game.Clicks);
    }

    [Fact]
    public void SettingsRejectConflictingTermsAfterNormalization()
    {
        var settings = new OpeningSettings { RequiredModifiers = "银·金·彩", ExcludedModifiers = "银金彩" };
        Assert.Throws<ArgumentException>(settings.Validate);
    }

    private static Task<OpeningResult> Run(ScriptedGame game, OpeningSettings settings, int timeoutMs = 1000) =>
        new OpeningRunner(game, Profile, _ => { }, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(timeoutMs))
            .RunAsync(settings, CancellationToken.None);

    private static ScreenText Terms(string first, string second = "沉重脚步") =>
        Frame(("敌人难度", 0.5, 0.39), (first, 0.25, 0.62), (second, 0.50, 0.62), ("下一步", 0.88, 0.91));

    private static ScreenText Cards(string marker, double markerY, string left, string middle, string right) =>
        Frame((marker, 0.50, markerY), (left, 0.23, 0.31), (middle, 0.50, 0.31), (right, 0.77, 0.31));

    private static ScreenText Frame(params (string Text, double X, double Y)[] lines) =>
        new(lines.Select(line => new TextLine(line.Text, new Position(line.X, line.Y))).ToArray());

    private sealed class ScriptedGame(params ScreenText[] pages) : IGameScreen
    {
        private int _current;
        private int _reads;
        private ScreenText? _lastFrame;
        public ScreenText? VaryLastFrame { get; set; }
        public int PausedFrames { get; set; }
        public ScreenText? MoveOnFirstClick { get; init; }
        private bool _moved;
        public List<(ScreenText Screen, Position Position)> Clicks { get; } = [];

        public Task<ScreenText> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PausedFrames > 0)
            {
                PausedFrames--;
                return Task.FromResult(new ScreenText([], "游戏暂停"));
            }
            var current = _current == 0 && _moved ? MoveOnFirstClick! : pages[_current];
            if (_current == pages.Length - 1 && VaryLastFrame is not null && _reads++ % 2 != 0)
            {
                current = VaryLastFrame;
            }

            _lastFrame = current;
            return Task.FromResult(current);
        }

        public void Click(ScreenText observedScreen, Position position, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Same(_lastFrame, observedScreen);
            if (_current == 0 && !_moved && MoveOnFirstClick is not null)
            {
                _moved = true;
                throw new GameFrameChangedException();
            }
            Assert.True(_current < pages.Length - 1, "The runner clicked the last screen instead of stopping.");
            Clicks.Add((observedScreen, position));
            _current++;
        }
    }
}
