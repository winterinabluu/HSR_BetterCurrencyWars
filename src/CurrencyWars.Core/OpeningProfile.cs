using System.Text.Json;

namespace CurrencyWars.Core;

public readonly record struct Position(double X, double Y);

public sealed record Area(double Left, double Top, double Right, double Bottom)
{
    public bool Contains(Position p) => p.X >= Left && p.X <= Right && p.Y >= Top && p.Y <= Bottom;

    internal bool IsValid => Left >= 0 && Left < Right && Right <= 1
        && Top >= 0 && Top < Bottom && Bottom <= 1;
}

public sealed record ButtonLabel(Area Area, string[] Labels)
{
    public bool IgnoreLatinOcrNoise { get; init; }
}

public sealed record OpeningProfile
{
    public required ButtonLabel Entrance { get; init; }
    public required ButtonLabel StandardMode { get; init; }
    public required ButtonLabel StartMatch { get; init; }
    public required ButtonLabel ModifierNext { get; init; }
    public required ButtonLabel ModifierHints { get; init; }
    public required Area ModifierTerms { get; init; }
    public required ButtonLabel ContinueOverlay { get; init; }
    public required ButtonLabel InvestmentEntry { get; init; }
    public required ButtonLabel InvestmentChoices { get; init; }
    public required Area[] InvestmentCards { get; init; }
    public required string[] SpecialInvestments { get; init; }
    public required ButtonLabel ConfirmInvestment { get; init; }
    public required ButtonLabel Board { get; init; }
    public required Position ExitBoard { get; init; }
    public required ButtonLabel Abandon { get; init; }
    public required ButtonLabel SettlementNext { get; init; }
    public required ButtonLabel SettlementReturn { get; init; }

    public static OpeningProfile Load(string path)
    {
        var profile = JsonSerializer.Deserialize<OpeningProfile>(
            File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (profile is null)
        {
            throw new InvalidDataException("页面配置为空。");
        }

        ButtonLabel[] buttons = [
            profile.Entrance, profile.StandardMode, profile.StartMatch, profile.ModifierNext,
            profile.ModifierHints, profile.ContinueOverlay, profile.InvestmentEntry,
            profile.InvestmentChoices, profile.ConfirmInvestment, profile.Board, profile.Abandon,
            profile.SettlementNext, profile.SettlementReturn
        ];
        if (buttons.Any(button => button?.Area?.IsValid != true || button.Labels is not { Length: > 0 }
            || button.Labels.Any(label => ScreenText.Normalize(label).Length == 0))
            || profile.ModifierTerms?.IsValid != true
            || profile.InvestmentCards is not { Length: 3 }
            || profile.InvestmentCards.Any(area => area?.IsValid != true)
            || profile.InvestmentCards.Zip(profile.InvestmentCards.Skip(1)).Any(pair => pair.First.Right >= pair.Second.Left)
            || profile.SpecialInvestments is null
            || profile.SpecialInvestments.Any(label => ScreenText.Normalize(label).Length == 0)
            || !(profile.ExitBoard.X > 0 && profile.ExitBoard.X < 1 && profile.ExitBoard.Y > 0 && profile.ExitBoard.Y < 1))
        {
            throw new InvalidDataException("页面配置中的文字标签、识别区域或退出位置无效。");
        }

        return profile;
    }
}
